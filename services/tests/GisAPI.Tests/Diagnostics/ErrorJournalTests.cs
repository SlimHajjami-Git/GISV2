using System.Security.Claims;
using FluentAssertions;
using GisAPI.Application.Features.Admin.ErrorJournal;
using GisAPI.Controllers;
using GisAPI.Diagnostics;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Middleware;
using GisAPI.Tests.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace GisAPI.Tests.Diagnostics;

/// <summary>Journal d'erreurs (migration 070) : d'où vient l'erreur, et ce qu'on garde ou non.</summary>
public class ErrorJournalTests
{
    private readonly ErrorJournal _journal = new();

    private List<ErrorEntry> Recorded()
    {
        var all = new List<ErrorEntry>();
        while (_journal.Reader.TryRead(out var e)) all.Add(e);
        return all;
    }

    private static PostgresException Pg(string state) => new("message", "ERROR", "ERROR", state);

    // ── Origine ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("42703", "database", "schema_mismatch", "critical")]
    [InlineData("57P01", "database", "db_unreachable", "critical")]
    [InlineData("57014", "database", "db_timeout", "error")]
    [InlineData("23502", "api", "db_constraint", "error")]
    public void Une_erreur_PostgreSQL_est_attribuee_selon_son_code(string state, string origin, string code, string severity) =>
        ErrorClassifier.Classify(new InvalidOperationException("enveloppe EF", Pg(state)))
            .Should().Be(new ErrorVerdict(origin, code, severity));

    [Fact]
    public void Le_service_appele_est_nomme_quand_le_reseau_echoue()
    {
        var ex = new HttpRequestException("refused");
        ErrorClassifier.Classify(ex, "GisAPI.Services.RustCommandPusher").Code.Should().Be("ingest_unreachable");
        ErrorClassifier.Classify(ex, "GisAPI.Services.GroqLlmService").Origin.Should().Be("external");
        ErrorClassifier.Classify(null, "GisAPI.Infrastructure.Caching.RedisCacheService").Origin.Should().Be("redis");
        ErrorClassifier.Classify(new Exception("Failed to connect to RabbitMQ after maximum retries"))
            .Should().Be(new ErrorVerdict("rabbitmq", "rabbitmq_unreachable", "critical"));
        ErrorClassifier.Classify(new NullReferenceException()).Origin.Should().Be("api");
    }

    [Fact]
    public async Task L_endroit_du_code_est_retrouve_meme_dans_une_methode_async()
    {
        var ex = await Record.ExceptionAsync(PlanteAsync);
        var (component, location) = ErrorClassifier.FindSource(ex);
        component.Should().Be("ErrorJournalTests.PlanteAsync");
        location.Should().StartWith("ErrorJournalTests.cs:");
    }

    private static async Task PlanteAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("x");
    }

    [Theory]
    [InlineData(1, "Boîtier GPS")]
    [InlineData(5, "Décodeur GPS (à confirmer)")]
    public void Une_trame_illisible_accuse_le_boitier_sauf_si_beaucoup_sont_touches(int devices, string responsible) =>
        ErrorDiagnosis.Explain("device", "frame_unreadable", devices).Responsible.Should().Be(responsible);

    // ── Confidentialité et regroupement ──────────────────────────────────

    [Theory]
    [InlineData("Host=db;Username=u;Password=Secr3t;Database=x", "Secr3t")]
    [InlineData("Authorization: Bearer abc.def", "abc.def")]
    [InlineData("{\"token\":\"abcdef\"}", "abcdef")]
    [InlineData("échec pour karim.test@client.tn", "karim.test")]
    [InlineData("clé clyk_ab12cd34 refusée", "ab12cd34")]
    public void Aucun_secret_n_est_garde(string text, string secret) =>
        ErrorSanitizer.Clean(text, 500).Should().NotContain(secret);

    [Fact]
    public void Meme_probleme_meme_empreinte_mais_un_boitier_par_ligne()
    {
        var logger = new ErrorJournalLoggerProvider(_journal).CreateLogger("GisAPI.Services.X");
        logger.LogError(new InvalidOperationException("a"), "Echec pour {DeviceId}", 12);
        logger.LogError(new InvalidOperationException("b"), "Echec pour {DeviceId}", 12);
        logger.LogError(new InvalidOperationException("c"), "Echec pour {DeviceId}", 13);

        var e = Recorded();
        e[0].Fingerprint.Should().Be(e[1].Fingerprint);
        e[2].Fingerprint.Should().NotBe(e[0].Fingerprint);
        e[2].GroupKey.Should().Be(e[0].GroupKey);
        e[2].DeviceId.Should().Be(13);
    }

    [Fact]
    public void Le_bruit_n_entre_pas_dans_le_journal()
    {
        var provider = new ErrorJournalLoggerProvider(_journal);
        provider.CreateLogger("GisAPI.Services.X").LogWarning("PURGE lancée");
        provider.CreateLogger("GisAPI.Services.X").LogError(new OperationCanceledException(), "annulé");
        provider.CreateLogger("Microsoft.AspNetCore.X").LogWarning(new Exception(), "avertissement du framework");
        provider.CreateLogger("GisAPI.Diagnostics.ErrorJournalWriter").LogError("le journal ne se journalise pas");
        Recorded().Should().BeEmpty();
    }

    // ── Middleware ───────────────────────────────────────────────────────

    private async Task<HttpContext> Run(RequestDelegate endpoint, string path = "/api/x", CancellationToken aborted = default)
    {
        var context = new DefaultHttpContext { RequestAborted = aborted };
        context.Request.Path = path;
        context.Request.Method = "GET";
        context.Request.Headers.Referer = "https://site.tn/reset?token=abc";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("companyId", "7"), new Claim("sub", "51") }, "test"));
        context.Response.Body = new MemoryStream();
        var handling = new ExceptionHandlingMiddleware(endpoint, NullLogger<ExceptionHandlingMiddleware>.Instance);
        await new RequestJournalMiddleware(handling.InvokeAsync, _journal, NullLogger<RequestJournalMiddleware>.Instance).InvokeAsync(context);
        return context;
    }

    [Fact]
    public async Task Une_exception_est_journalisee_avec_sa_requete_et_sa_reference()
    {
        var context = await Run(_ => throw new InvalidOperationException("boum"));

        context.Response.StatusCode.Should().Be(500);
        var e = Recorded().Should().ContainSingle().Subject;
        (e.Severity, e.Origin, e.HttpStatus, e.CompanyId, e.UserId).Should().Be(("error", "api", 500, 7, 51));
        e.Message.Should().Be("boum");
        e.Page.Should().Be("/reset", "les paramètres d'une adresse portent des jetons");
        context.Response.Headers[RequestJournalMiddleware.HeaderName].ToString().Should().Be(e.TraceId);
        context.Response.Body.Position = 0;
        (await new StreamReader(context.Response.Body).ReadToEndAsync()).Should().Contain(e.TraceId);
    }

    [Fact]
    public async Task Une_saisie_refusee_n_est_qu_un_avertissement()
    {
        await Run(_ => throw new DomainException("Kilométrage invalide"));
        var e = Recorded().Should().ContainSingle().Subject;
        (e.Severity, e.Origin, e.Code, e.HttpStatus).Should().Be(("warning", "request", "business_rule", 400));
    }

    [Fact]
    public async Task Un_500_rendu_par_un_controleur_est_vu_une_seule_fois()
    {
        await Run(c => { c.Response.StatusCode = 500; return Task.CompletedTask; });
        Recorded().Should().ContainSingle().Which.Code.Should().Be("http_500");

        await Run(c => { c.Items[ErrorJournal.LoggedItem] = true; c.Response.StatusCode = 500; return Task.CompletedTask; });
        Recorded().Should().BeEmpty("le contrôleur l'a déjà journalisée avec son exception");
    }

    [Fact]
    public async Task Un_refus_prevu_par_l_abonnement_n_est_pas_une_erreur()
    {
        await Run(c => { c.Items[ErrorJournal.ExpectedRefusalItem] = true; c.Response.StatusCode = 403; return Task.CompletedTask; });
        Recorded().Should().BeEmpty();

        await Run(c => { c.Response.StatusCode = 403; return Task.CompletedTask; });
        Recorded().Should().ContainSingle("un droit manquant, lui, reste visible").Which.Code.Should().Be("http_403");
    }

    [Fact]
    public async Task Deux_adresses_inconnues_sont_deux_problemes()
    {
        foreach (var path in new[] { "/api/ancienne/1", "/api/ancienne/2", "/api/autre" })
            await Run(c => { c.Request.Path = path; c.Response.StatusCode = 404; return Task.CompletedTask; });
        Recorded().Select(e => e.Fingerprint).Distinct().Should().HaveCount(2, "seul le numéro change entre les deux premières");
    }

    [Fact]
    public async Task Ni_le_succes_ni_le_401_ni_un_client_parti_ne_sont_des_erreurs()
    {
        await Run(_ => Task.CompletedTask);
        await Run(c => { c.Response.StatusCode = 401; return Task.CompletedTask; });
        var parti = await Run(_ => throw new OperationCanceledException(), aborted: new CancellationToken(true));
        parti.Response.StatusCode.Should().Be(499);
        Recorded().Should().BeEmpty();
    }

    // ── Route ouverte sans session : le contenu envoyé ne doit pas pouvoir remplir la table ──

    private List<ErrorEntry> Report(bool connecte, IEnumerable<ClientErrorDto> errors)
    {
        var identity = connecte ? new ClaimsIdentity(new[] { new Claim("companyId", "7") }, "test") : new ClaimsIdentity();
        var controller = new ClientErrorsController(_journal)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } }
        };
        controller.Report(new ClientErrorsRequest(errors.ToList()));
        return Recorded();
    }

    private static readonly string[] Kinds = { "javascript", "chunk_load", "api_unreachable", "offline", "gateway_error", "inventé" };

    /// <summary>Tout ce que l'appelant choisit varie à chaque envoi : type, message, écran, méthode, adresse, statut.</summary>
    private static IEnumerable<ClientErrorDto> Varied() => Enumerable.Range(0, 300).Select(i =>
    {
        var mot = new string((char)('a' + i % 26), 1 + i / 26);
        return new ClientErrorDto(Kinds[i % Kinds.Length], $"erreur {mot}", $"pile {mot}", $"/{mot}", mot, $"/api/{mot}", 500 + i, null);
    });

    [Fact]
    public void Un_visiteur_anonyme_ne_peut_creer_que_cinq_lignes()
    {
        var anonymes = Report(connecte: false, Varied());
        anonymes.Should().HaveCount(300, "chaque erreur est comptée");
        anonymes.Select(e => e.Fingerprint).Distinct().Should().HaveCount(5);
        anonymes.Should().NotContain(e => e.Severity == "critical");
        anonymes[^1].Message.Should().StartWith("erreur ", "le dernier message reste lisible");

        // Ni gonfler ni réécrire les lignes des utilisateurs connectés.
        Report(connecte: true, Varied()).Select(e => e.Fingerprint).Should().NotIntersectWith(anonymes.Select(e => e.Fingerprint));
    }

    [Fact]
    public void Un_utilisateur_connecte_garde_une_ligne_par_probleme()
    {
        ClientErrorDto Js(string message, string page) => new("javascript", message, null, page, null, null, null, null);
        Report(connecte: true, new[] { Js("x is undefined", "/monitoring"), Js("x is undefined", "/monitoring"), Js("y is null", "/monitoring"), Js("x is undefined", "/rapports") })
            .Select(e => e.Fingerprint).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task Une_methode_HTTP_inventee_ne_cree_pas_de_ligne()
    {
        foreach (var method in new[] { "GET", "POST", "ABC", "DEF", "GHI" })
            await Run(c => { c.Request.Method = method; c.Response.StatusCode = 404; return Task.CompletedTask; });
        Recorded().Select(e => e.Fingerprint).Distinct().Should().HaveCount(3, "GET, POST, et une seule ligne pour les inventées");
    }

    /// <summary>Constaté en réel : une colonne manquante donnait trois lignes pour une seule panne.</summary>
    [Fact]
    public async Task Une_panne_SQL_ne_donne_qu_une_ligne_meme_signalee_deux_fois_par_EF()
    {
        var accessor = new HttpContextAccessor();
        var provider = new ErrorJournalLoggerProvider(_journal);
        void Ef(HttpContext c)
        {
            accessor.HttpContext = c;
            provider.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogError("Failed executing DbCommand");
            provider.CreateLogger("Microsoft.EntityFrameworkCore.Query").LogError(Pg("42703"), "An exception occurred");
        }

        await Run(c => { Ef(c); throw Pg("42703"); });
        Recorded().Should().ContainSingle().Which.HttpStatus.Should().Be(500);

        await Run(c => { Ef(c); return Task.CompletedTask; });
        Recorded().Should().ContainSingle("avalée sans un mot, elle doit rester visible").Which.Code.Should().Be("schema_mismatch");
    }

    // ── Écran ────────────────────────────────────────────────────────────

    private static SystemError Row(string fp, string severity, string origin, string group, string? imei = null, DateTime? resolved = null) => new()
    {
        Fingerprint = fp, GroupKey = group, Severity = severity, Service = "ingest", Origin = origin, Code = "frame_unreadable",
        Message = fp, DeviceUid = imei, TraceIds = new() { "ref-" + fp }, Occurrences = 1,
        FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow, ResolvedAt = resolved
    };

    [Fact]
    public async Task La_liste_montre_le_grave_et_compte_les_boitiers_touches()
    {
        using var db = TestDbContextFactory.Create();
        db.SystemErrors.AddRange(
            Row("a", "error", "device", "g", "111"), Row("b", "critical", "device", "g", "222"),
            Row("c", "warning", "request", "h"), Row("d", "error", "api", "i", resolved: DateTime.UtcNow));
        await db.SaveChangesAsync();
        var handlers = new ErrorJournalHandlers(db);

        var list = await handlers.Handle(new GetSystemErrorsQuery(new(null, null, null, null, 24, false), 1, 50), default);
        list.Items.Select(i => i.Message).Should().BeEquivalentTo("a", "b");
        list.Items.Should().OnlyContain(i => i.AffectedDevices == 2);

        var byReference = await handlers.Handle(new GetSystemErrorsQuery(new("all", null, null, "ref-c", 24, false), 1, 50), default);
        byReference.Items.Should().ContainSingle().Which.Message.Should().Be("c");

        var summary = await handlers.Handle(new GetSystemErrorSummaryQuery(24), default);
        (summary.Critical, summary.Errors, summary.Warnings, summary.Devices).Should().Be((1, 1, 1, 2));
    }

    [Fact]
    public async Task Resoudre_puis_rouvrir()
    {
        using var db = TestDbContextFactory.Create();
        db.SystemErrors.Add(Row("a", "error", "api", "g"));
        await db.SaveChangesAsync();
        var handlers = new ErrorJournalHandlers(db);
        var id = db.SystemErrors.Single().Id;

        await handlers.Handle(new SetSystemErrorResolvedCommand(id, true, 3), default);
        (await handlers.Handle(new GetSystemErrorDetailQuery(id), default)).Summary.Resolved.Should().BeTrue();
        await handlers.Handle(new SetSystemErrorResolvedCommand(id, false, 3), default);
        db.SystemErrors.Single().ResolvedByUserId.Should().BeNull();
        await FluentActions.Awaiting(() => handlers.Handle(new GetSystemErrorDetailQuery(999), default)).Should().ThrowAsync<NotFoundException>();
    }
}
