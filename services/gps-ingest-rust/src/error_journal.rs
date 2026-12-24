//! Journal d'erreurs (migration 070) : enregistre dans `system_errors` les `warn!` / `error!` déjà
//! écrits dans le service, avec leur ORIGINE (boîtier, réseau, base, RabbitMQ, notre code…) et le
//! boîtier concerné. Une couche `tracing` s'en charge : aucun point d'appel n'a à la connaître.
//!
//! Même contrat que l'API .NET : la fonction SQL `record_system_error(jsonb)`. Les valeurs de
//! `severity`, `origin` et `code` sont lues par ErrorDiagnosis.cs — ne pas les renommer d'un seul côté.
//!
//! Jamais bloquant : un événement est déposé dans une file bornée, une tâche regroupe les répétitions
//! et écrit toutes les 5 secondes. Base injoignable : les erreurs attendent en mémoire son retour.

use std::{
    collections::{BTreeMap, HashMap},
    fmt::Debug,
    hash::{DefaultHasher, Hash, Hasher},
    sync::atomic::{AtomicU64, Ordering},
    time::Duration,
};

use chrono::{DateTime, Utc};
use serde_json::{json, Value};
use sqlx::PgPool;
use tokio::sync::{mpsc, oneshot};
use tracing::{
    field::{Field, Visit},
    span::{Attributes, Id, Record},
    Event, Level, Metadata, Subscriber,
};
use tracing_subscriber::{layer::Context, registry::LookupSpan, Layer};

const QUEUE: usize = 2000;
const MAX_PENDING: usize = 1000;
const FLUSH_EVERY: Duration = Duration::from_secs(5);
/// Cible du span de connexion : la sortie console la masque (voir `main.rs`).
pub const SPAN_TARGET: &str = "error_journal_ctx";

static DROPPED: AtomicU64 = AtomicU64::new(0);

/// À appeler dès qu'une connexion révèle son boîtier : toutes ses erreurs suivantes le porteront,
/// y compris celles dont le message ne le nomme pas (« Failed to process payload »).
pub fn identify_connection(imei: &str) {
    tracing::Span::current().record("imei", imei);
}

/// Contexte d'une connexion, hérité par toutes les erreurs émises pendant qu'elle dure.
pub fn connection_span(protocol: &str, port: u16, peer: &str) -> tracing::Span {
    tracing::error_span!(target: "error_journal_ctx", "connexion", protocol, port, peer, imei = tracing::field::Empty)
}

type Fields = BTreeMap<String, String>;

#[derive(Default, Clone)]
struct Collector(Fields);

impl Visit for Collector {
    fn record_debug(&mut self, field: &Field, value: &dyn Debug) {
        self.0.insert(field.name().to_string(), format!("{value:?}"));
    }
    fn record_str(&mut self, field: &Field, value: &str) {
        self.0.insert(field.name().to_string(), value.to_string());
    }
}

#[derive(Debug, Clone)]
struct Entry {
    fingerprint: String,
    group_key: String,
    severity: &'static str,
    origin: &'static str,
    code: &'static str,
    component: String,
    location: String,
    message: String,
    detail: Option<String>,
    fields: Fields,
    occurrences: u64,
    first_seen: DateTime<Utc>,
    last_seen: DateTime<Utc>,
}

enum Message {
    Error(Box<Entry>),
    Flush(oneshot::Sender<()>),
}

/// Poignée d'arrêt : vide le journal avant de quitter.
#[derive(Clone)]
pub struct Journal(mpsc::Sender<Message>);

impl Journal {
    pub async fn flush(&self) {
        let (done, wait) = oneshot::channel();
        if self.0.send(Message::Flush(done)).await.is_ok() {
            let _ = tokio::time::timeout(Duration::from_secs(3), wait).await;
        }
    }
}

pub struct ErrorJournalLayer(mpsc::Sender<Message>);

pub struct Receiver(mpsc::Receiver<Message>);

pub fn channel() -> (ErrorJournalLayer, Journal, Receiver) {
    let (tx, rx) = mpsc::channel(QUEUE);
    (ErrorJournalLayer(tx.clone()), Journal(tx), Receiver(rx))
}

impl<S> Layer<S> for ErrorJournalLayer
where
    S: Subscriber + for<'a> LookupSpan<'a>,
{
    fn on_new_span(&self, attrs: &Attributes<'_>, id: &Id, ctx: Context<'_, S>) {
        if let Some(span) = ctx.span(id) {
            let mut collector = Collector::default();
            attrs.record(&mut collector);
            span.extensions_mut().insert(collector);
        }
    }

    fn on_record(&self, id: &Id, values: &Record<'_>, ctx: Context<'_, S>) {
        if let Some(span) = ctx.span(id) {
            if let Some(collector) = span.extensions_mut().get_mut::<Collector>() {
                values.record(collector);
            }
        }
    }

    fn on_event(&self, event: &Event<'_>, ctx: Context<'_, S>) {
        if !is_ours(event.metadata()) {
            return;
        }
        let mut fields = Fields::new();
        if let Some(scope) = ctx.event_scope(event) {
            for span in scope.from_root() {
                if let Some(collector) = span.extensions().get::<Collector>() {
                    fields.extend(collector.0.clone());
                }
            }
        }
        // Les champs de l'événement priment sur ceux de la connexion.
        let mut collector = Collector(fields);
        event.record(&mut collector);

        if let Some(entry) = build(event.metadata(), collector.0) {
            if self.0.try_send(Message::Error(Box::new(entry))).is_err() {
                DROPPED.fetch_add(1, Ordering::Relaxed);
            }
        }
    }
}

/// Notre code dès l'avertissement ; les bibliothèques (sqlx, amqprs…) seulement en erreur.
fn is_ours(meta: &Metadata<'_>) -> bool {
    if meta.target().starts_with("gps_ingest_rust") {
        *meta.level() <= Level::WARN
    } else {
        *meta.level() == Level::ERROR && meta.target() != SPAN_TARGET
    }
}

struct Verdict {
    severity: &'static str,
    origin: &'static str,
    code: &'static str,
}

const fn verdict(severity: &'static str, origin: &'static str, code: &'static str) -> Option<Verdict> {
    Some(Verdict { severity, origin, code })
}

/// D'où vient l'erreur ? D'abord la CAUSE (texte de l'erreur : base, Redis, RabbitMQ, réseau), qui
/// dit la vérité même quand le message parle d'une trame ; ensuite le message lui-même.
/// `None` : événement métier ou fonctionnement normal, sans place dans un journal d'erreurs.
fn classify(level: &Level, message: &str, cause: &str) -> Option<Verdict> {
    let m = message.to_lowercase();
    let c = cause.to_lowercase();
    let has = |text: &str, words: &[&str]| words.iter().any(|w| text.contains(w));

    if has(&m, &["fuel theft", "abnormal", "no active tcp connection", "immobilization detected", "failed to apply local time"]) {
        return None;
    }
    if has(&m, &["panique"]) {
        return verdict("critical", "ingest", "panic");
    }
    if has(&m, &["terminated unexpectedly", "http api server failed"]) {
        return verdict("critical", "ingest", "listener_down");
    }

    if !c.is_empty() {
        if has(&c, &["does not exist"]) && has(&c, &["column", "relation", "function"]) {
            return verdict("critical", "database", "schema_mismatch");
        }
        if has(&c, &["pooltimedout", "poolclosed", "pool timed out", "error communicating with database", "terminating connection", "the database system is"]) {
            return verdict("critical", "database", "db_unreachable");
        }
        // Valeur interdite par la base : c'est notre requête qui est fautive, pas le serveur.
        if has(&c, &["violates", "value too long"]) {
            return verdict("error", "ingest", "db_constraint");
        }
        if has(&c, &["pgdatabaseerror", "returned from database"]) {
            return verdict("error", "database", "db_error");
        }
    }
    if m.contains("redis") {
        return verdict("error", "redis", "redis_unreachable");
    }
    if has(&m, &["rabbitmq", "publish"]) {
        return verdict("critical", "rabbitmq", "rabbitmq_unreachable");
    }
    if has(&m, &["osrm", "valhalla", "geocoding"]) {
        return verdict("warning", "external", if m.contains("geocoding") { "nominatim" } else { "map_matching" });
    }

    if has(&m, &["mat porté par plusieurs"]) {
        return verdict("error", "device", "mat_duplicate");
    }
    if has(&m, &["deleted by admin"]) {
        return verdict("warning", "device", "device_blocked");
    }
    if has(&m, &["dropping frame", "mat prefix found but", "no imei in connection map", "connexion non identifiée",
                 "boîtier non identifié", "before login", "not registered in gps_devices", "for unknown device"]) {
        return verdict("error", "device", "unidentified");
    }
    // Port sans décodeur : configuration de NOTRE service, malgré le mot « decoder ».
    if has(&m, &["no decoder registered"]) {
        return verdict("error", "ingest", "ingest_error");
    }
    if has(&m, &["réattribuée", "mismatch"]) {
        return verdict("warning", "device", "identity_changed");
    }
    if has(&m, &["in the future", "date in future", "invalid noron datetime"]) {
        return verdict("error", "device", "bad_clock");
    }
    if has(&m, &["out of range"]) {
        return verdict("warning", "device", "bad_coordinates");
    }
    if has(&m, &["odometer", "gps artifact"]) {
        return verdict("warning", "device", "odometer_invalid");
    }
    if has(&m, &["rejected by gps validator", "speed", "jump", "teleport", "spike"]) {
        return verdict("warning", "device", "position_rejected");
    }
    // Avant « lecture » : une connexion coupée n'est pas une trame illisible.
    if has(&m, &["read failed", "lecture tcp", "ack", "to socket", "auto-recovery command", "send pending command", "connection handler exited"])
        && (has(&c, &["os error", "connectionreset", "brokenpipe", "timedout", "unexpectedeof", "notconnected", "connection reset", "broken pipe"]))
    {
        return verdict("warning", "network", "connection_lost");
    }
    if has(&m, &["frame lost", "individual frame"]) {
        return verdict("error", "device", "frame_unreadable");
    }
    if has(&m, &["decode", "failed to parse", "malformed", "non-utf8", "oversized", "unknown noron", "unknown protocol", "failed to process payload"]) {
        return verdict("error", "device", "payload_unreadable");
    }

    match *level {
        Level::ERROR => verdict("error", "ingest", "ingest_error"),
        _ => verdict("warning", "ingest", "ingest_warning"),
    }
}

fn build(meta: &Metadata<'_>, mut fields: Fields) -> Option<Entry> {
    let message = fields.remove("message").unwrap_or_default();
    let cause = ["err", "error", "e", "redis_err"].iter().find_map(|k| fields.remove(*k));
    let v = classify(meta.level(), &message, cause.as_deref().unwrap_or(""))?;

    // Noron nomme « device_id » l'identifiant TEXTE du boîtier : l'id de base est un petit entier.
    if let Some(id) = fields.get("device_id").cloned() {
        if id.parse::<i32>().is_err() {
            fields.remove("device_id");
            fields.entry("device_uid".into()).or_insert(id);
        }
    }

    let file = meta.file().unwrap_or("").replace('\\', "/");
    let file = file.rsplit("src/").next().unwrap_or("").to_string();
    // Une ligne PAR boîtier seulement quand il est en cause : Nominatim ou Redis en panne donnerait
    // sinon une ligne pour chaque véhicule du parc.
    let device = if matches!(v.origin, "device" | "network") { device_key(&fields) } else { String::new() };

    // Le message littéral, sans ses valeurs : c'est lui qui identifie le problème, pas la ligne du
    // fichier, qui change à chaque version.
    let group = format!("{}|{}|{}|{}|{}", v.origin, v.code, file, normalize(&message), fields.get("protocol").map_or("", |p| p));
    let now = Utc::now();
    Some(Entry {
        fingerprint: hash(&format!("{group}|{device}")),
        group_key: hash(&group),
        severity: v.severity,
        origin: v.origin,
        code: v.code,
        component: format!("ingest/{file}"),
        location: format!("{file}:{}", meta.line().unwrap_or(0)),
        message,
        detail: cause,
        fields,
        occurrences: 1,
        first_seen: now,
        last_seen: now,
    })
}

/// Ce qui désigne le boîtier. Non identifié : l'adresse IP sans le port, qui change à chaque connexion.
fn device_key(fields: &Fields) -> String {
    for key in ["imei", "device_uid", "device_id"] {
        if let Some(v) = fields.get(key).filter(|v| !v.is_empty()) {
            return v.clone();
        }
    }
    if let Some(mat) = fields.get("mat").map(|m| clean_mat(m)).filter(|m| !m.is_empty()) {
        return mat;
    }
    fields.get("peer").map_or(String::new(), |p| {
        p.trim_start_matches("Some(\"").trim_end_matches("\")").rsplit_once(':').map_or(p.as_str(), |(ip, _)| ip).to_string()
    })
}

/// `mat = ?option` s'écrit « Some("NR08G0664") » ou « None ».
fn clean_mat(raw: &str) -> String {
    if raw == "None" {
        return String::new();
    }
    raw.trim_start_matches("Some(\"").trim_end_matches("\")").to_string()
}

/// Remplace les nombres : « GPS artifact … : 52310 » et « … : 52311 » sont le même problème. La cause
/// recopiée en fin de message (« : error sending… ») varie d'un essai à l'autre : elle ne compte pas.
fn normalize(message: &str) -> String {
    let message = message.split(": error").next().unwrap_or(message);
    let mut out = String::with_capacity(message.len());
    let mut in_number = false;
    for ch in message.chars().take(300) {
        if ch.is_ascii_digit() {
            if !in_number {
                // Signe d'une coordonnée (« ,-9.2 »), mais pas le tiret de « NEMS-6100 ».
                if out.ends_with(",-") || out.ends_with(" -") {
                    out.pop();
                }
                out.push('#');
            }
            in_number = true;
        } else if !(in_number && ch == '.') {
            in_number = false;
            out.push(ch);
        }
    }
    out
}

fn hash(text: &str) -> String {
    let mut h = DefaultHasher::new();
    text.hash(&mut h);
    format!("rs-{:016x}", h.finish())
}

/// Au plus `max` octets, sans couper un caractère ; `\0` est refusé par jsonb.
fn clip(text: &str, max: usize) -> String {
    let mut end = text.len().min(max);
    while !text.is_char_boundary(end) {
        end -= 1;
    }
    text[..end].replace('\0', "")
}

impl Entry {
    fn to_json(&self) -> Value {
        let get = |k: &str| self.fields.get(k).filter(|v| !v.is_empty()).cloned();
        let int = |k: &str| get(k).and_then(|v| v.parse::<i32>().ok()).filter(|v| *v > 0);
        let context: serde_json::Map<String, Value> = self
            .fields
            .iter()
            .map(|(k, v)| (k.clone(), Value::String(clip(v, 600))))
            .collect();
        let message = match &self.detail {
            Some(d) => format!("{} — {}", self.message, clip(d.lines().next().unwrap_or(""), 300)),
            None => self.message.clone(),
        };
        json!({
            "fingerprint": self.fingerprint,
            "group_key": self.group_key,
            "severity": self.severity,
            "service": "ingest",
            "origin": self.origin,
            "code": self.code,
            "component": self.component,
            "location": self.location,
            "message": clip(&message, 1500),
            "detail": self.detail.as_deref().map(|d| clip(d, 8000)),
            "company_id": int("company_id"),
            "vehicle_id": int("vehicle_id"),
            "device_id": int("device_id"),
            "device_uid": get("imei").or_else(|| get("device_uid")),
            "mat": get("mat").map(|m| clean_mat(&m)).filter(|m| !m.is_empty()),
            "context": context,
            "occurrences": self.occurrences,
            "first_seen_at": self.first_seen.to_rfc3339(),
            "last_seen_at": self.last_seen.to_rfc3339(),
        })
    }
}

/// Lance la tâche d'écriture. Elle n'émet QUE sur stderr : un `warn!` ici se journaliserait lui-même.
pub fn spawn_writer(pool: PgPool, mut rx: Receiver) {
    tokio::spawn(async move {
        let mut pending: HashMap<String, Entry> = HashMap::new();
        let mut tick = tokio::time::interval(FLUSH_EVERY);
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            tokio::select! {
                message = rx.0.recv() => match message {
                    Some(Message::Error(entry)) => merge(&mut pending, *entry),
                    Some(Message::Flush(done)) => {
                        write(&pool, &mut pending).await;
                        let _ = done.send(());
                    }
                    None => break,
                },
                _ = tick.tick() => write(&pool, &mut pending).await,
            }
        }
    });
}

fn merge(pending: &mut HashMap<String, Entry>, mut entry: Entry) {
    if let Some(older) = pending.get(&entry.fingerprint) {
        entry.occurrences += older.occurrences;
        entry.first_seen = older.first_seen;
    } else if pending.len() >= MAX_PENDING {
        DROPPED.fetch_add(1, Ordering::Relaxed);
        return;
    }
    pending.insert(entry.fingerprint.clone(), entry);
}

async fn write(pool: &PgPool, pending: &mut HashMap<String, Entry>) {
    let dropped = DROPPED.swap(0, Ordering::Relaxed);
    if dropped > 0 {
        eprintln!("error_journal: {dropped} erreur(s) non enregistrée(s), file pleine");
    }
    for key in pending.keys().cloned().collect::<Vec<_>>() {
        let payload = pending[&key].to_json().to_string();
        let result = tokio::time::timeout(
            Duration::from_secs(5),
            sqlx::query("SELECT record_system_error($1::jsonb)").bind(payload).execute(pool),
        )
        .await;
        match result {
            Ok(Ok(_)) => {}
            // La base a répondu et refuse (migration 070 non jouée, valeur invalide) : réessayer ne sert à rien.
            Ok(Err(sqlx::Error::Database(e))) => eprintln!("error_journal: écriture refusée ({e}) — migration 070 jouée ?"),
            // Injoignable : on garde tout pour le prochain passage.
            Ok(Err(e)) => return eprintln!("error_journal: base injoignable, {} problème(s) en attente ({e})", pending.len()),
            Err(_) => return eprintln!("error_journal: base trop lente, {} problème(s) en attente", pending.len()),
        }
        pending.remove(&key);
    }
}

/// Une panique dans une tâche ne laissait qu'une ligne sur stderr : la connexion du boîtier mourait
/// sans trace. Le comportement par défaut (stderr) est conservé.
pub fn install_panic_hook() {
    let default = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        default(info);
        let place = info.location().map(|l| format!("{}:{}", l.file(), l.line())).unwrap_or_default();
        let reason = info
            .payload()
            .downcast_ref::<&str>()
            .map(|s| s.to_string())
            .or_else(|| info.payload().downcast_ref::<String>().cloned())
            .unwrap_or_else(|| "cause inconnue".into());
        tracing::error!(place = %place, error = %reason, "Panique dans le service d'ingestion");
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    use tracing::Instrument;
    use tracing_subscriber::prelude::*;

    fn origin_of(message: &str, cause: &str) -> Option<(&'static str, &'static str, &'static str)> {
        classify(&Level::WARN, message, cause).map(|v| (v.severity, v.origin, v.code))
    }

    /// Le cas qui compte : une trame valide perdue parce que la BASE est tombée n'accuse pas le boîtier.
    #[test]
    fn une_panne_de_base_n_accuse_pas_le_boitier() {
        let m = "Failed to process individual frame - FRAME LOST";
        assert_eq!(origin_of(m, "PoolTimedOut"), Some(("critical", "database", "db_unreachable")));
        assert_eq!(origin_of(m, "error returned from database: null value in column \"x\" violates not-null constraint"), Some(("error", "ingest", "db_constraint")));
        assert_eq!(origin_of(m, "frame too short: 12"), Some(("error", "device", "frame_unreadable")));
        assert_eq!(origin_of(m, "column \"x\" of relation \"gps_positions\" does not exist"), Some(("critical", "database", "schema_mismatch")));
    }

    #[test]
    fn chaque_famille_de_messages_a_son_origine() {
        let cas = [
            ("Dropping frame - no IMEI learned and no valid MAT prefix", "", "device", "unidentified"),
            ("Teltonika frame skipped: date in future", "", "device", "bad_clock"),
            ("Lecture TCP en échec : connexion fermée", "Os { code: 104, kind: ConnectionReset }", "network", "connection_lost"),
            ("GT06: failed to write login ACK", "Broken pipe (os error 32)", "network", "connection_lost"),
            ("TCP connection handler exited with error", "Connection reset by peer (os error 104)", "network", "connection_lost"),
            ("GT06: decode error — resetting buffer", "bad crc", "device", "payload_unreadable"),
            ("Failed to cache position in Redis", "timeout", "redis", "redis_unreachable"),
            ("Failed to publish telemetry event", "channel closed", "rabbitmq", "rabbitmq_unreachable"),
            ("TCP listener terminated unexpectedly", "x", "ingest", "listener_down"),
            ("Failed to insert trip", "oups", "ingest", "ingest_warning"),
            ("REJECTED info frame: MAT mismatch — frame stored to debug log", "", "device", "identity_changed"),
            ("GT06: unknown protocol number — keeping connection open", "", "device", "payload_unreadable"),
            ("Invalid Noron datetime, using current time", "", "device", "bad_clock"),
            ("No decoder registered for protocol", "", "ingest", "ingest_error"),
        ];
        for (message, cause, origin, code) in cas {
            let v = origin_of(message, cause).unwrap_or_else(|| panic!("{message} ignoré"));
            assert_eq!((v.1, v.2), (origin, code), "{message}");
        }
        assert!(origin_of("Possible fuel theft detected", "").is_none(), "un événement métier n'est pas une erreur");
    }

    async fn capture(f: impl std::future::Future<Output = ()>) -> Vec<Entry> {
        let (layer, _journal, mut rx) = channel();
        let _guard = tracing_subscriber::registry().with(layer).set_default();
        f.await;
        let mut out = Vec::new();
        while let Ok(Message::Error(e)) = rx.0.try_recv() {
            out.push(*e);
        }
        out
    }

    #[tokio::test]
    async fn l_erreur_herite_du_boitier_de_sa_connexion() {
        // Le span se crée DANS la capture : créé avant, il n'aurait aucun abonné.
        let entries = capture(async {
            async {
                tracing::warn!(error = "x", "Failed to decode Noron packet");
                identify_connection("860141071579602");
                tracing::warn!(error = "x", "Failed to decode Noron packet");
            }
            .instrument(connection_span("noron", 6300, "10.0.0.1:4000"))
            .await;
        })
        .await;
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].to_json()["device_uid"], Value::Null);
        assert_eq!(entries[1].to_json()["device_uid"], "860141071579602");
        assert_eq!(entries[1].to_json()["context"]["port"], "6300");
        // Même problème, boîtiers différents : lignes distinctes, même groupe.
        assert_ne!(entries[0].fingerprint, entries[1].fingerprint);
        assert_eq!(entries[0].group_key, entries[1].group_key);
    }

    #[tokio::test]
    async fn les_repetitions_ne_font_qu_une_ligne() {
        let entries = capture(async {
            for port in 4000..4005 {
                tracing::warn!(peer = %format!("10.0.0.1:{port}"), mat = ?None::<String>, "Dropping frame - no IMEI learned and no valid MAT prefix");
            }
        })
        .await;
        let mut pending = HashMap::new();
        entries.into_iter().for_each(|e| merge(&mut pending, e));
        assert_eq!(pending.len(), 1);
        assert_eq!(pending.values().next().unwrap().occurrences, 5);
    }

    #[tokio::test]
    async fn une_panne_commune_ne_fait_pas_une_ligne_par_boitier() {
        let entries = capture(async {
            tracing::warn!(imei = "111", "Geocoding error for 36.38,10.13: error sending request");
            tracing::warn!(imei = "222", "Geocoding error for 35.1,-9.2: error trying to connect");
        })
        .await;
        assert_eq!(entries[0].fingerprint, entries[1].fingerprint);
    }

    #[test]
    fn identifiant_texte_noron_et_mat_optionnel() {
        assert_eq!(clean_mat("Some(\"NR08G0664\")"), "NR08G0664");
        assert_eq!(clean_mat("None"), "");
        assert_eq!(clip("é\0é", 3), "é");
        assert_eq!(normalize("odometer: 52310.5 km"), "odometer: # km");
    }
}
