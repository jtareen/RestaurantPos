namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// The whole customer bill as one picture, drawn at send time once the paper width is known.
///
/// A proportional face, a reversed table header and thin rules between items are things the
/// printer's ROM fonts cannot do, so the bill is drawn rather than sent as text. The text bill it
/// replaces travels with it: if the drawing fails, that prints instead, the same way an Urdu row
/// that cannot be drawn prints in English.
/// </summary>
/// <param name="Fallback">
/// The text-mode bill. Also what the plain-text file is written from, so a bill recovered from
/// disk still reads in Notepad.
/// </param>
public sealed record BillSheet(
    BillPrintModel Model,
    PrintLanguageOptions Language,
    IReadOnlyList<PrintBlock> Fallback) : PrintBlock;

public static class BillSheetDocumentBuilder
{
    public static PrintDocument Build(BillPrintModel model, PrintLanguageOptions language)
    {
        // Same description and file name as the text bill, so logs, snackbars and the files on
        // disk read exactly as they did before.
        var text = BillDocumentBuilder.Build(model, language);

        var document = new PrintDocument(text.Role, text.Description, text.FileSlug);
        document.Blocks.Add(new BillSheet(model, language, text.Blocks));

        return document;
    }
}
