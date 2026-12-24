using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

namespace GisAPI.Middleware;

/// <summary>
/// Limitation de débit de l'API. Seules les routes ci-dessous sont plafonnées ; tout le
/// reste passe sans limite (rafraîchissement de jeton, hub SignalR et lectures compris).
/// Les partitions sont chaînées : une requête doit passer toutes celles qui la visent.
/// L'adresse IP vient de X-Forwarded-For derrière Traefik (AssistantController.ResolveClientIp).
///
/// Sortie du corps de Program.cs pour être testée telle qu'elle est branchée : DEF-030
/// venait d'une route (la connexion) absente de cette chaîne, ce qu'un test rejouant
/// sa propre copie de la chaîne ne pouvait pas voir.
/// </summary>
public static class RateLimitPolicies
{
    public const string TooManyQuestionsMessage =
        "Trop de questions en peu de temps. Patientez quelques instants avant de réessayer.";

    public const string TooManyRegistrationsMessage =
        "Trop de demandes d'inscription en peu de temps. Réessayez dans une heure.";

    public const string TooManyRequestsMessage =
        "Trop de requêtes en peu de temps. Patientez quelques instants avant de réessayer.";

    /// <summary>Retry-After quand le limiteur n'en fournit pas (fenêtre glissante de l'assistant).</summary>
    public const int DefaultRetryAfterSeconds = 30;

    public static bool IsAssistant(HttpContext c) => c.Request.Path.StartsWithSegments("/api/assistant");

    // Génération d'un jeton d'API (migration 064) : la route vérifie un MOT DE PASSE. Sans plafond,
    // un jeton de session volé servirait à deviner le mot de passe du compte à la chaîne. Seul le
    // POST est compté : la liste des jetons (GET) n'entame pas le quota. La création et la révocation
    // d'une clé d'automatisation (migration 069) vérifient elles aussi la session et, pour la création,
    // un mot de passe : même plafond. L'échange d'une clé a le sien (IsApiKeyExchange).
    public static bool IsApiTokenGeneration(HttpContext c) =>
        HttpMethods.IsPost(c.Request.Method)
        && ((c.Request.Path.StartsWithSegments("/api/api-tokens") && !IsApiKeyExchange(c))
            || c.Request.Path.StartsWithSegments("/api/api-keys"));

    public const string TooManyApiTokenAttemptsMessage =
        "Trop de tentatives de génération de jeton depuis ce réseau. Patientez une minute avant de réessayer.";

    /// <summary>Essais de génération de jeton par minute et par adresse IP.</summary>
    public const int ApiTokenAttemptsPerMinutePerIp = 5;

    // Échange d'une clé d'automatisation contre un jeton (migration 069), ouvert SANS session. La
    // clé (256 bits) ne se devine pas ; le plafond protège la base d'une tâche qui boucle. Il est plus
    // large que la génération : une tâche qui pagine échange une clé par page, à la suite.
    public static bool IsApiKeyExchange(HttpContext c) =>
        HttpMethods.IsPost(c.Request.Method) && c.Request.Path.StartsWithSegments("/api/api-tokens/echange");

    public const string TooManyApiKeyExchangesMessage =
        "Trop d'échanges de clé d'API depuis ce réseau. Patientez une minute avant de réessayer.";

    /// <summary>Échanges de clé par minute et par adresse IP.</summary>
    public const int ApiKeyExchangesPerMinutePerIp = 30;

    // Invoice scan hits the paid Groq VISION model per request — throttle per IP
    // so an authenticated user (or a runaway client retry) can't drain cost/disk.
    public static bool IsInvoiceScan(HttpContext c) => c.Request.Path.StartsWithSegments("/api/costs/scan-invoice");

    // L'inscription libre est la seule route d'écriture ouverte sans jeton : sans
    // plafond, une boucle crée des milliers de sociétés et d'utilisateurs. Deux
    // barrières : une par adresse IP, et une globale qui borne les dégâts d'un
    // réseau de machines.
    // Le renvoi de confirmation est plafonné avec l'inscription : sans cela, il
    // servirait à noyer une boîte mail sous des courriels que NOUS envoyons.
    public static bool IsRegister(HttpContext c) =>
        c.Request.Path.StartsWithSegments("/api/auth/register")
        || c.Request.Path.StartsWithSegments("/api/auth/resend-confirmation");

    // Diagnostic d'installation rouvert sans jeton le 28/09/2026 (DeviceCheckController,
    // action StatutPublic). Sa réponse ne rattache aucun boîtier à un client, mais elle dit
    // si un identifiant est enregistré. Un installateur fait quelques recherches par
    // intervention, pas vingt par minute. La route AUTHENTIFIÉE (/api/devicecheck/lookup)
    // n'est pas visée : StartsWithSegments compare des SEGMENTS entiers, donc « /status »
    // ne l'attrape pas.
    //
    // CE PLAFOND NE REND PAS UN BALAYAGE IMPOSSIBLE, et il ne faut pas le croire (corrigé
    // le 29/09/2026). Depuis que le matricule est accepté, l'espace de clés n'est plus
    // celui des IMEI : 423 des 440 matricules s'écrivent « NR08G » + 4 chiffres, soit
    // 10 000 valeurs — balayables en moins d'une heure malgré ces plafonds, qui bornent le
    // débit et non le volume. Ce qui protège vraiment est ailleurs, dans la réponse
    // elle-même : elle ne rattache le boîtier à aucun client, et depuis cette même date
    // elle ne renvoie plus l'IMEI quand la recherche s'est faite par matricule — sans quoi
    // l'IMEI, clé d'entrée de l'ingestion, se reconstituait pour presque tout le parc.
    public static bool IsPublicDeviceCheck(HttpContext c) =>
        c.Request.Path.StartsWithSegments("/api/devicecheck/status");

    // Erreurs remontées par le navigateur (migration 070) : route ouverte sans session, une erreur
    // pouvant précéder la connexion. Un écran qui plante en boucle, ou un tiers, ne doit pas remplir la base.
    public static bool IsClientErrorReport(HttpContext c) => c.Request.Path.StartsWithSegments("/api/client-errors");

    public static void Configure(RateLimiterOptions options, IConfiguration configuration)
    {
        // For /api/assistant we apply a CHAINED limiter (both parts must pass): a per-IP
        // sliding window (spam/abuse) AND a service-wide fixed window (a hard cost ceiling
        // across all IPs).
        var aiPerIpPerMin  = configuration.GetValue<int?>("AiAssistant:RequestsPerMinutePerIp") ?? 10;
        var aiGlobalPerMin = configuration.GetValue<int?>("AiAssistant:GlobalRequestsPerMinute") ?? 90;
        // Connexion : réglable par déploiement sans reconstruire l'image, au cas où un
        // client nombreux derrière une même adresse publique buterait sur le plafond.
        var loginPerIpPerMin = configuration.GetValue<int?>("Auth:LoginAttemptsPerMinutePerIp")
            ?? GisAPI.Controllers.AuthController.DefaultLoginAttemptsPerMinutePerIp;

        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            // -3) connexion : plafond par IP contre la force brute (DEF-030)
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                GisAPI.Controllers.AuthController.LoginAttemptPartition(ctx, loginPerIpPerMin)),
            // -2,5) génération de jeton d'API : 5 essais par minute et par IP (vérifie un mot de passe)
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsApiTokenGeneration(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "apitoken:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = ApiTokenAttemptsPerMinutePerIp,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // -2,4) échange d'une clé d'automatisation : 30 par minute et par IP (sans session)
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsApiKeyExchange(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "apikey:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = ApiKeyExchangesPerMinutePerIp,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // -2) mot de passe oublié : 5 demandes par heure et par IP
            PartitionedRateLimiter.Create<HttpContext, string>(
                GisAPI.Controllers.AuthController.PasswordResetRequestPartition),
            // -1) inscription libre : 3 par heure et par IP, 30 par heure au total
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsRegister(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "register:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 3,
                            Window = TimeSpan.FromHours(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsRegister(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "register-global",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 30,
                            Window = TimeSpan.FromHours(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // -0,5) diagnostic boîtier public : 20 par minute et par IP, 400 par minute au
            // total. Le premier plafond suffit à rendre un balayage d'IMEI inexploitable ;
            // le second borne ce qu'un réseau de machines obtiendrait.
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsPublicDeviceCheck(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "devicecheck:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsPublicDeviceCheck(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "devicecheck-global",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 400,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // -0,2) erreurs du navigateur : 20 envois par minute et par IP, 120 par minute au total
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsClientErrorReport(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "clienterr:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsClientErrorReport(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter("clienterr-global",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 120,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // 0) invoice scan: per-IP fixed window (runs before auth, so partition by IP)
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsInvoiceScan(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "scan:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 12,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // 1) per-IP sliding window
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsAssistant(ctx)
                    ? RateLimitPartition.GetSlidingWindowLimiter(
                        "ip:" + GisAPI.Controllers.AssistantController.ResolveClientIp(ctx),
                        _ => new SlidingWindowRateLimiterOptions
                        {
                            PermitLimit = aiPerIpPerMin,
                            Window = TimeSpan.FromMinutes(1),
                            SegmentsPerWindow = 6,
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")),
            // 2) service-wide fixed window (cost safety net)
            PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                IsAssistant(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter("assistant-global",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = aiGlobalPerMin,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter("open")));

        options.OnRejected = async (context, token) =>
        {
            var http = context.HttpContext;
            http.Response.Headers["Retry-After"] =
                RetryAfterSeconds(context.Lease).ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsJsonAsync(new
            {
                status = 429,
                message = RejectionMessage(http)
            }, token);
        };
    }

    /// <summary>
    /// Un message unique disait « Trop de questions » à quelqu'un qui se connecte ou
    /// s'inscrit, et « quelques instants » quand la reprise n'arrive qu'une heure plus tard.
    /// </summary>
    public static string RejectionMessage(HttpContext http) =>
        IsApiKeyExchange(http)
            ? TooManyApiKeyExchangesMessage
            : IsApiTokenGeneration(http)
                ? TooManyApiTokenAttemptsMessage
        : GisAPI.Controllers.AuthController.IsLoginAttempt(http)
            ? GisAPI.Controllers.AuthController.TooManyLoginAttemptsMessage
            : GisAPI.Controllers.AuthController.IsPasswordResetRequest(http)
                ? GisAPI.Controllers.AuthController.TooManyPasswordResetRequestsMessage
                : IsRegister(http)
                    ? TooManyRegistrationsMessage
                    : IsAssistant(http)
                        ? TooManyQuestionsMessage
                        : TooManyRequestsMessage;

    /// <summary>
    /// Une fenêtre fixe annonce la LONGUEUR de sa fenêtre, pas le temps qui en reste :
    /// Retry-After est donc une borne haute, jamais une reprise trop tôt. La fenêtre
    /// glissante de l'assistant n'annonce rien, d'où la valeur par défaut.
    /// </summary>
    public static int RetryAfterSeconds(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
            ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
            : DefaultRetryAfterSeconds;
}
