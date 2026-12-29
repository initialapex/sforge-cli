using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text;
using Sforge.Core.Config;
using Sforge.Core.Repo;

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
    private const string Chinese = "自動測試中，請不要操作滑鼠和鍵盤";
    private const string English = "Automated test in progress. Please do not use the mouse or keyboard.";

    /// <summary>The text for the <c>developerLanguage</c> that applies in a folder; English when none can be read.</summary>
    public static string ForFolder(string folder)
    {
        try
        {
            return RepoLocation.Find(folder) is { } location && IsChinese(SforgeConfig.Locate(location).DeveloperLanguage)
                ? Chinese
                : English;
        }
        catch (Exception)
        {
            // The settings only choose the language here; whatever is wrong with them must not stop a launch.
            return English;
        }
    }

    // developerLanguage takes any name of a language, not only a language tag.
    private static bool IsChinese(string? language) =>
        language is not null
        && (language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            || language.Contains("中文", StringComparison.Ordinal)
            || language.Contains("Chinese", StringComparison.OrdinalIgnoreCase));
}

/// <summary>The picture of the banner: a frame along the edges and the text at the top, both translucent.</summary>
public static class BannerImage
{
    private const int Opacity = 255 * 70 / 100;

    /// <param name="scale">The scale of the monitor: 1 at 96 DPI.</param>
    public static Bitmap Paint(int width, int height, float scale, string text)
    {
        // Premultiplied alpha is what UpdateLayeredWindow takes.
        var image = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(image);
        using var red = new SolidBrush(Color.FromArgb(Opacity, 220, 0, 0));

        // The parts must not overlap: painted twice, a place would be less translucent.
        var frame = (int)(10 * scale);
        graphics.FillRectangle(red, 0, 0, width, frame);
        graphics.FillRectangle(red, 0, height - frame, width, frame);
        graphics.FillRectangle(red, 0, frame, frame, height - 2 * frame);
        graphics.FillRectangle(red, width - frame, frame, frame, height - 2 * frame);

        using var font = new Font("Microsoft JhengHei UI", 20 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        var size = graphics.MeasureString(text, font);
        var (marginX, marginY) = (16 * scale, 6 * scale);
        var box = Rectangle.Round(new RectangleF(
            (width - size.Width) / 2 - marginX, frame, size.Width + 2 * marginX, size.Height + 2 * marginY));
        graphics.FillRectangle(red, box);

        // ClearType would leave colored edges on a transparent image.
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var white = new SolidBrush(Color.FromArgb(Opacity + 50, 255, 255, 255));
        graphics.DrawString(text, font, white, box.X + marginX, box.Y + marginY);
        return image;
    }
}

/// <summary>Starts the process that shows the banner while the app under test runs.</summary>
public static class BannerProcess
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Never throws: a launch goes on without its banner.</summary>
    public static BannerStatus Show(string sforgeExecutable, int appProcessId, string text)
    {
        try
        {
            var info = new ProcessStartInfo(sforgeExecutable,
                ["ui", "banner", "--pid", appProcessId.ToString(CultureInfo.InvariantCulture), "--text", text])
            {
                // Not the current folder, which nobody could delete while the banner is there.
                WorkingDirectory = Path.GetDirectoryName(sforgeExecutable),
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var banner = Process.Start(info)!;
            var shown = false;
            try
            {
                var answer = banner.StandardOutput.ReadLineAsync();
                if (!answer.Wait(AnswerTimeout))
                {
                    return BannerStatus.Failed($"The banner process did not answer within {AnswerTimeout.TotalSeconds:0} s.");
                }

                shown = answer.Result == BannerWindow.ShownAnswer;
                return shown
                    ? BannerStatus.Shown(banner.Id)
                    : BannerStatus.Failed(answer.Result ?? "The banner process ended without an answer.");
            }
            finally
            {
                if (!shown)
                {
                    // Otherwise a slow process could still show its banner after the launch reported none.
                    banner.Kill();
                }
            }
        }
        catch (Exception ex)
        {
            return BannerStatus.Failed(ex.GetBaseException().Message);
        }
    }
}
