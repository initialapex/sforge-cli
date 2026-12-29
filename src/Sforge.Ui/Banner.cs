using System.Drawing;

namespace Sforge.Ui;

/// <summary>What became of the test banner of a launch; <c>data.banner</c> of <c>sforge ui launch --json</c>.</summary>
/// <param name="State"><c>shown</c>, <c>off</c> (<c>--no-banner</c>), or <c>failed</c>.</param>
public sealed record BannerStatus(string State, int? ProcessId, string? Error)
{
    public static readonly BannerStatus Off = new("off", null, null);

    public static BannerStatus Shown(int processId) => new("shown", processId, null);

    public static BannerStatus Failed(string error) => new("failed", null, error);
}

/// <summary>The words on the banner, in the developer's language.</summary>
public static class BannerText
{
    /// <summary>The text for the <c>developerLanguage</c> that applies in a folder; English when none can be read.</summary>
    public static string ForFolder(string folder) => throw new NotImplementedException();
}

/// <summary>The picture of the banner: a frame along the edges and the text at the top, both translucent.</summary>
public static class BannerImage
{
    public static Bitmap Paint(int width, int height, float scale, string text) => throw new NotImplementedException();
}

/// <summary>Starts the process that shows the banner while the app under test runs.</summary>
public static class BannerProcess
{
    public static BannerStatus Show(string sforgeExecutable, int appProcessId, string text) => throw new NotImplementedException();
}
