using GisAPI.Domain.Entities;

namespace GisAPI.Application.Features.Admin.ErrorJournal;

/// <summary>Réponse à « d'où vient le problème ? » : à qui la faute, pourquoi, et quoi faire.</summary>
public record ErrorDiagnosisDto(string Responsible, string Cause, string Action);

/// <summary>
/// Traduit (origine, code) en une explication utile. Calculé à la lecture et non stocké : préciser un
/// texte profite aussi aux erreurs déjà enregistrées.
/// </summary>
public static class ErrorDiagnosis
{
    /// <summary>
    /// Au-delà, le même défaut de lecture sur autant de boîtiers DIFFÉRENTS n'est plus une panne de
    /// boîtier : c'est notre décodeur, ou une version de firmware qu'il ne connaît pas.
    /// </summary>
    public const int DecoderSuspectedFrom = 5;

    private static readonly HashSet<string> DecodingCodes = new() { "frame_unreadable", "payload_unreadable" };

    public static ErrorDiagnosisDto Explain(string origin, string code, int affectedDevices)
    {
        if (origin == SystemErrorOrigins.Device && DecodingCodes.Contains(code) && affectedDevices >= DecoderSuspectedFrom)
            return new("Décodeur GPS (à confirmer)",
                $"{affectedDevices} boîtiers différents envoient des trames que nous ne savons pas lire : c'est plus probablement notre décodeur, ou une version de firmware non prise en charge, qu'une panne de boîtier.",
                "Comparer la trame du contexte avec le décodeur du protocole (services/gps-ingest-rust/src/telemetry).");

        return (origin, code) switch
        {
            (SystemErrorOrigins.Device, "unidentified") => new("Boîtier GPS",
                "Le boîtier envoie des positions sans dire qui il est (ni IMEI ni MAT connu) : elles sont perdues.",
                "Redémarrer le boîtier par SMS pour qu'il renvoie son identité, ou vérifier son MAT dans « Boîtiers GPS »."),
            (SystemErrorOrigins.Device, "mat_duplicate") => new("Configuration du boîtier",
                "Plusieurs boîtiers portent le même MAT : aucune position n'est attribuée, pour ne pas les mélanger.",
                "Corriger le MAT sur l'un des appareils ou dans « Boîtiers GPS »."),
            (SystemErrorOrigins.Device, "device_blocked") => new("Boîtier supprimé",
                "Un boîtier supprimé par l'administration émet encore ; ses trames sont ignorées.",
                "Le débrancher, ou le débloquer dans « Boîtiers GPS » s'il est réinstallé."),
            (SystemErrorOrigins.Device, "frame_unreadable" or "payload_unreadable") => new("Boîtier GPS",
                "La trame reçue est incomplète ou illisible, et peu de boîtiers sont touchés.",
                "Vérifier le réseau, l'alimentation et la version du boîtier ; la trame brute est dans le contexte."),
            (SystemErrorOrigins.Device, "bad_clock") => new("Boîtier GPS",
                "L'horloge du boîtier est fausse : il date ses positions dans le futur, elles sont refusées.",
                "Redémarrer le boîtier à ciel ouvert pour qu'il reprenne l'heure GPS."),
            (SystemErrorOrigins.Device, "bad_coordinates" or "position_rejected") => new("Boîtier GPS",
                "La position reçue est impossible (saut, vitesse ou coordonnées aberrantes) et a été écartée ou corrigée.",
                "Si c'est fréquent, vérifier l'antenne GPS et l'emplacement du boîtier."),
            (SystemErrorOrigins.Device, "odometer_invalid") => new("Boîtier GPS",
                "Le compteur kilométrique envoyé est invraisemblable et a été ignoré.",
                "Si cela dure, déclarer les données CAN du boîtier non fiables."),
            (SystemErrorOrigins.Device, "identity_changed") => new("Configuration du boîtier",
                "Le MAT ou le firmware annoncé diffère de celui de sa fiche.",
                "Vérifier que le bon appareil est monté sur le véhicule."),
            (SystemErrorOrigins.Device, _) => new("Boîtier GPS",
                "Le boîtier a envoyé une donnée que l'ingestion a refusée.",
                "Consulter la trame brute dans le contexte."),

            (SystemErrorOrigins.Network, "api_unreachable") => new("Réseau ou API arrêtée",
                "Le navigateur n'a obtenu aucune réponse de l'API.",
                "Un seul utilisateur : sa connexion. Plusieurs au même moment : vérifier que l'API tourne."),
            (SystemErrorOrigins.Network, "gateway_error") => new("Hébergement",
                "Le serveur web a répondu à la place de l'API : elle était arrêtée, en redémarrage ou trop lente.",
                "Vérifier l'état du pod gis-api et ses redémarrages."),
            (SystemErrorOrigins.Network, _) => new("Réseau de l'opérateur",
                "La liaison avec le boîtier a été coupée ; il se reconnecte normalement seul.",
                "Si un même boîtier revient souvent : couverture GSM, carte SIM ou alimentation."),

            (SystemErrorOrigins.Database, "schema_mismatch") => new("Déploiement",
                "Le code attend une colonne ou une table absente de la base : une migration SQL n'a pas été jouée.",
                "Jouer le fichier manquant de migrations/ (toujours AVANT le nouveau pod)."),
            (SystemErrorOrigins.Database, "db_unreachable") => new("Base de données",
                "PostgreSQL ne répond pas : toute l'application est touchée.",
                "Vérifier le pod postgres-0, son disque et le réseau."),
            (SystemErrorOrigins.Database, "db_timeout") => new("Base de données ou requête trop lourde",
                "Une requête SQL a dépassé son délai.",
                "Repérer la requête à l'endroit indiqué et l'examiner avec EXPLAIN."),
            (SystemErrorOrigins.Database, _) => new("Base de données",
                "PostgreSQL a refusé ou interrompu une opération.",
                "Lire le message exact dans le détail technique."),

            (SystemErrorOrigins.RabbitMq, _) => new("Messagerie (RabbitMQ)",
                "La file de messages entre l'ingestion et l'API ne répond pas : alertes et temps réel sont dégradés.",
                "Vérifier le pod RabbitMQ, puis redémarrer l'API si ses consommateurs se sont arrêtés."),
            (SystemErrorOrigins.Redis, _) => new("Cache (Redis)",
                "Le cache des positions en direct ne répond pas ou n'est pas configuré : la carte se rafraîchit moins vite.",
                "Vérifier le pod Redis et le réglage Redis:ConnectionString."),

            (SystemErrorOrigins.Ingest, "ingest_unreachable") => new("Réception des trames GPS",
                "L'API n'a pas pu joindre l'ingestion pour envoyer une commande au boîtier.",
                "Vérifier le pod gps-ingest ; la commande part à la prochaine trame du boîtier."),
            (SystemErrorOrigins.Ingest, "listener_down") => new("Réception des trames GPS",
                "Un port de réception s'est arrêté : TOUS les boîtiers de ce protocole sont muets.",
                "Redémarrer le pod gps-ingest sans attendre."),
            (SystemErrorOrigins.Ingest, "db_constraint") => new("Réception des trames GPS",
                "Le service Rust a tenté d'écrire une valeur que la base interdit : la trame, elle, était valide.",
                "Lire la colonne citée dans le message, puis comparer la requête SQL et la table."),
            (SystemErrorOrigins.Ingest, _) => new("Réception des trames GPS",
                "Défaut de notre code : le service Rust a rencontré une erreur interne.",
                "Ouvrir le fichier et la ligne indiqués dans services/gps-ingest-rust."),

            (SystemErrorOrigins.Frontend, "chunk_load") => new("Nouvelle version en ligne",
                "L'onglet était ouvert depuis avant un déploiement et demande un fichier qui n'existe plus.",
                "Rien à corriger : recharger la page suffit."),
            (SystemErrorOrigins.Frontend, _) => new("Interface web",
                "Défaut de notre code : une erreur JavaScript s'est produite dans l'écran indiqué.",
                "Reproduire sur cet écran ; la pile d'appels est dans le détail technique."),

            (SystemErrorOrigins.External, _) => new("Service externe",
                $"Un service dont nous dépendons ({code}) n'a pas répondu correctement.",
                "Vérifier sa disponibilité, sa clé d'accès et son quota."),

            (SystemErrorOrigins.Request, _) => new("Requête refusée",
                "L'API a refusé l'appel : saisie invalide, droit manquant ou adresse inconnue.",
                "Normal si c'est isolé. Fréquent sur un même écran : il envoie probablement une mauvaise requête."),

            (_, "db_constraint") => new("Serveur applicatif (API)",
                "Le code a tenté d'écrire une valeur que la base interdit (contrainte, longueur, valeur obligatoire).",
                "Ajouter le contrôle manquant à l'endroit indiqué."),
            _ => new("Serveur applicatif (API)",
                "Défaut de notre code : l'API a rencontré une erreur non prévue.",
                "Ouvrir le fichier et la ligne indiqués ; la pile complète est dans le détail technique.")
        };
    }
}
