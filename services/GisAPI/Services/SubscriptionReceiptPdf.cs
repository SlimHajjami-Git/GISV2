using GisAPI.Application.Common;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GisAPI.Services;

/// <summary>
/// Reçu de règlement joint à la confirmation de paiement, à la forme du modèle de facture Belive
/// (30/12/2026). PAS une facture : la numérotation légale, l'identité fiscale de l'émetteur et la TVA
/// ne sont définies nulle part dans l'application, et le document le dit. Aucune mention HT ou TVA :
/// on n'atteste que le montant réglé. À remplacer quand ces mentions seront fournies (règle n°19).
/// </summary>
public static class SubscriptionReceiptPdf
{
    private const string Ink = "#1e293b";
    private const string Muted = "#64748b";
    private const string Heading = "#1f4e79";
    private const string HeadFill = "#d9e2f3";
    private const string SoftFill = "#f2f2f2";
    private const string TotalFill = "#fff2cc";

    private static readonly Lazy<byte[]> Logo = new(() =>
    {
        using var stream = typeof(SubscriptionReceiptPdf).Assembly.GetManifestResourceStream("belive-logo.png")
            ?? throw new InvalidOperationException("Logo du reçu absent de l'application.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });

    public static byte[] Build(SubscriptionEmailTemplates.PaymentContext c, int orderId, DateTime paidAtUtc)
    {
        string Date(DateTime? utc) => utc is DateTime d ? TimeZoneInfo.ConvertTimeFromUtc(d, c.Zone).ToString("dd/MM/yyyy") : "—";
        var paidOn = Date(paidAtUtc);

        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginHorizontal(55);
            page.MarginVertical(32);
            page.DefaultTextStyle(t => t.FontSize(10.5f).FontColor(Ink));

            page.Header().Width(130).Image(Logo.Value);

            page.Content().PaddingTop(36).Column(col =>
            {
                col.Item().AlignRight().Text($"Date : {paidOn}").Bold();
                col.Item().PaddingTop(14).AlignCenter().Text("REÇU DE RÈGLEMENT").FontSize(18).Bold().Underline();

                col.Item().PaddingTop(42).PaddingHorizontal(6).Row(row =>
                {
                    row.RelativeItem(3).Column(e =>
                    {
                        e.Item().Text("ÉMETTEUR").FontSize(12).Bold().FontColor(Heading);
                        e.Item().Text("BELIVE");
                        e.Item().Text($"E-mail : {SubscriptionEmailTemplates.ContactAddress}");
                    });
                    row.RelativeItem(2).Column(e =>
                    {
                        e.Item().Text("CLIENT").FontSize(12).Bold().FontColor(Heading);
                        e.Item().Text(c.CompanyName);
                    });
                });

                col.Item().PaddingTop(42).PaddingBottom(8).Text("Détail du règlement").FontSize(12).Bold().FontColor(Heading);
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(cd =>
                    {
                        cd.RelativeColumn(4);
                        cd.RelativeColumn(1.4f);
                        cd.RelativeColumn(2);
                        cd.RelativeColumn(1.8f);
                    });

                    IContainer Cell(string? fill = null) =>
                        (fill == null ? table.Cell().Border(0.75f) : table.Cell().Border(0.75f).Background(fill)).PaddingHorizontal(6);
                    void Head(string text) => Cell(HeadFill).PaddingVertical(4).AlignCenter().AlignMiddle().Text(text).Bold().AlignCenter();

                    Cell(HeadFill).PaddingVertical(4).AlignMiddle().Text("Désignation / Description").Bold();
                    Head("Nombre de véhicules");
                    Head("Période");
                    Head("Montant réglé");

                    Cell().PaddingVertical(12).AlignMiddle().Column(d =>
                    {
                        d.Item().Text("Abonnement à l'application Calypso pour la gestion d'un parc automobile.");
                        d.Item().PaddingTop(3).Text($"Formule : Calypso GPA, {SubscriptionEmailTemplates.CycleLabel(c.BillingCycle)}");
                    });
                    Cell().AlignCenter().AlignMiddle().Text(c.VehicleCount.ToString());
                    Cell().AlignMiddle().Text($"du {Date(c.StartsAtUtc)}\nau {Date(c.ExpiresAtUtc)}").AlignCenter();
                    Cell().AlignCenter().AlignMiddle().Text(c.Amount);
                });

                // Récapitulatif : fond gris pour les libellés, le montant en évidence.
                col.Item().PaddingTop(42).Table(table =>
                {
                    table.ColumnsDefinition(cd => { cd.RelativeColumn(); cd.RelativeColumn(); });
                    void Line(string label, string value)
                    {
                        table.Cell().Background(SoftFill).PaddingHorizontal(6).PaddingVertical(3).Text(label);
                        table.Cell().PaddingHorizontal(6).PaddingVertical(3).Text(value);
                    }
                    Line("Référence de la commande", $"#{orderId}");
                    Line("Date du règlement", paidOn);
                    table.Cell().Background(SoftFill).PaddingHorizontal(6).PaddingVertical(3).Text("Montant réglé").Bold();
                    table.Cell().Background(TotalFill).PaddingHorizontal(6).PaddingVertical(3).Text(c.Amount).Bold();
                });
            });

            page.Footer().Text($"Ce reçu atteste votre règlement et ne constitue pas une facture. Contact : {SubscriptionEmailTemplates.ContactAddress}")
                .FontSize(9).FontColor(Muted);
        })).GeneratePdf();
    }
}
