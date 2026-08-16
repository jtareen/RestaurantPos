namespace RestaurantPos.Web.Services.Media;

/// <summary>
/// Bound from the "Images" section of appsettings. Everything about where files live and how
/// they are re-encoded is here rather than scattered through the upload path.
/// </summary>
public sealed class ImageOptions
{
    /// <summary>
    /// Absolute path, outside the application directory. Publishing overwrites wwwroot, so
    /// anything stored there disappears on the first deployment after the client uploads.
    /// </summary>
    public string RootPath { get; set; } = @"C:\RestaurantPos\media";

    /// <summary>URL prefix the media folder is served under.</summary>
    public string RequestPath { get; set; } = "/media";

    /// <summary>
    /// Cap on what the browser may send, enforced by InputFile. Generous, because the client
    /// uploads straight off a PC — the resize afterwards is what actually matters.
    /// </summary>
    public long MaxUploadBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>Longest edge of the stored image. The POS grid shows these around 200px.</summary>
    public int MaxDimension { get; set; } = 400;

    /// <summary>WebP quality. 80 is the usual point where artefacts stop being visible.</summary>
    public int Quality { get; set; } = 80;

    /// <summary>
    /// Refuse anything above this many megapixels before decoding it. A 200KB file can expand
    /// to gigabytes in memory if it is crafted to.
    /// </summary>
    public int MaxMegapixels { get; set; } = 60;
}