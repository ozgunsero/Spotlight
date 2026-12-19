using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SetupBuilder.Core.Manifest;
using SetupBuilder.Core.Payload;

namespace PackInstaller;

internal static class Program
{
    private static readonly JsonSerializerOptions ProjectJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static int Main(string[] args)
    {
        try
        {
            var projectPath = ResolveProjectPath(args);
            Console.WriteLine($"Proje yukleniyor: {projectPath}");

            var project = LoadProject(projectPath);
            var manifest = project.Manifest ?? throw new InvalidDataException("Manifest alani eksik.");

            var assets = BuildAssets(project, manifest);
            var excludes = ParseExcludePatterns(project.ExcludePatterns);

            var issues = ManifestValidator.Validate(manifest);
            if (issues.Count > 0)
            {
                Console.Error.WriteLine("Manifest dogrulama hatalari:");
                foreach (var issue in issues)
                    Console.Error.WriteLine($"  - {issue}");
                return 1;
            }

            var rasterizer = CreateIconRasterizer(project.SetupIconSourcePath);
            if (!string.IsNullOrWhiteSpace(project.SetupIconSourcePath) && rasterizer is null)
                Console.WriteLine($"Uyari: Setup simgesi okunamadi, engine sablon simgesi korunacak: {project.SetupIconSourcePath}");

            var request = new PayloadBuildRequest
            {
                Manifest = manifest,
                SourceDirectory = project.SourceDirectory,
                EngineTemplatePath = project.EngineTemplatePath,
                OutputSetupPath = project.OutputSetupPath,
                Assets = assets,
                ExcludePatterns = excludes,
                SetupIconRasterizer = rasterizer
            };

            PayloadPhase? lastPhase = null;
            var progress = new Progress<PayloadProgress>(p =>
            {
                if (p.Phase != lastPhase)
                {
                    lastPhase = p.Phase;
                    Console.WriteLine($"[{p.Phase}]...");
                }
            });

            var result = PayloadWriter.Build(request, progress);

            const double mb = 1024.0 * 1024.0;
            Console.WriteLine();
            Console.WriteLine("Installer basariyla olusturuldu:");
            Console.WriteLine($"  Setup Path   : {result.SetupPath}");
            Console.WriteLine($"  File Count   : {result.FileCount}");
            Console.WriteLine($"  Uncompressed : {(result.UncompressedBytes / mb).ToString("F2", CultureInfo.InvariantCulture)} MB ({result.UncompressedBytes:N0} bytes)");
            Console.WriteLine($"  Compressed   : {(result.CompressedBytes / mb).ToString("F2", CultureInfo.InvariantCulture)} MB ({result.CompressedBytes:N0} bytes)");
            Console.WriteLine($"  Total Setup  : {(result.TotalSetupBytes / mb).ToString("F2", CultureInfo.InvariantCulture)} MB ({result.TotalSetupBytes:N0} bytes)");
            Console.WriteLine($"  Ratio        : {(result.Ratio * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%");
            Console.WriteLine($"  SHA-256      : {result.Sha256Hex}");
            if (!string.IsNullOrWhiteSpace(result.IconMessage))
                Console.WriteLine($"  Icon Patch   : {result.IconMessage}");

            return 0;
        }
        catch (PayloadException ex)
        {
            Console.Error.WriteLine($"Payload hatasi: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Beklenmeyen hata: {ex}");
            return 1;
        }
    }

    private static string ResolveProjectPath(string[] args)
    {
        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
        {
            var explicitPath = Path.GetFullPath(args[0]);
            if (!File.Exists(explicitPath))
                throw new FileNotFoundException($"Proje dosyasi bulunamadi: {explicitPath}");
            return explicitPath;
        }

        foreach (var startDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(startDir);
            for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                var direct = Path.Combine(dir.FullName, "Spotlight.sbproj");
                if (File.Exists(direct))
                    return direct;

                var underInstaller = Path.Combine(dir.FullName, "installer", "Spotlight.sbproj");
                if (File.Exists(underInstaller))
                    return underInstaller;
            }
        }

        throw new FileNotFoundException("Spotlight.sbproj bulunamadi.");
    }

    private static BuilderProjectDto LoadProject(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<BuilderProjectDto>(json, ProjectJsonOptions)
               ?? throw new InvalidDataException($"Proje dosyasi cozumlenemedi: {path}");
    }

    private static List<PayloadAsset> BuildAssets(BuilderProjectDto project, InstallManifest manifest)
    {
        var assets = new List<PayloadAsset>();

        if (!string.IsNullOrWhiteSpace(project.IconSourcePath) && File.Exists(project.IconSourcePath))
        {
            var iconAssetName = string.IsNullOrWhiteSpace(manifest.Product.IconAssetName)
                ? Path.GetFileName(project.IconSourcePath)
                : manifest.Product.IconAssetName;
            manifest.Product.IconAssetName = iconAssetName;
            assets.Add(new PayloadAsset(iconAssetName, project.IconSourcePath));
        }
        else
        {
            manifest.Product.IconAssetName = null;
        }

        if (manifest.Install.CreateUninstaller &&
            manifest.Install.CreateUninstallShortcut &&
            !string.IsNullOrWhiteSpace(project.UninstallIconSourcePath) &&
            File.Exists(project.UninstallIconSourcePath))
        {
            var uninstallAssetName = string.IsNullOrWhiteSpace(manifest.Product.UninstallIconAssetName)
                ? Path.GetFileName(project.UninstallIconSourcePath)
                : manifest.Product.UninstallIconAssetName;
            manifest.Product.UninstallIconAssetName = uninstallAssetName;
            assets.Add(new PayloadAsset(uninstallAssetName, project.UninstallIconSourcePath));
        }
        else
        {
            manifest.Product.UninstallIconAssetName = null;
        }

        if (manifest.License is not null)
        {
            if (!string.IsNullOrWhiteSpace(project.LicenseSourcePath) && File.Exists(project.LicenseSourcePath))
            {
                var isRtf = Path.GetExtension(project.LicenseSourcePath)
                    .Equals(".rtf", StringComparison.OrdinalIgnoreCase);
                var licenseAssetName = string.IsNullOrWhiteSpace(manifest.License.AssetName)
                    ? (isRtf ? "license.rtf" : "license.txt")
                    : manifest.License.AssetName;
                manifest.License.AssetName = licenseAssetName;
                manifest.License.Format = isRtf ? LicenseFormat.Rtf : LicenseFormat.PlainText;
                assets.Add(new PayloadAsset(licenseAssetName, project.LicenseSourcePath));
            }
            else
            {
                Console.WriteLine($"Uyari: Lisans dosyasi bulunamadi ({project.LicenseSourcePath}); lisans adimi atlanacak.");
                manifest.License = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(project.BannerSourcePath) && File.Exists(project.BannerSourcePath))
        {
            var bannerAssetName = string.IsNullOrWhiteSpace(manifest.Ui.BannerAssetName)
                ? Path.GetFileName(project.BannerSourcePath)
                : manifest.Ui.BannerAssetName;
            manifest.Ui.BannerAssetName = bannerAssetName;
            assets.Add(new PayloadAsset(bannerAssetName, project.BannerSourcePath));
        }
        else
        {
            manifest.Ui.BannerAssetName = null;
        }

        if (project.ThemeImages is not null)
        {
            manifest.Ui.Theme.HeaderImageAsset = AddThemeAsset(assets, project.ThemeImages.HeaderImage);
            manifest.Ui.Theme.FullBackgroundImageAsset = AddThemeAsset(assets, project.ThemeImages.FullBackgroundImage);
            manifest.Ui.Theme.BackgroundImageAsset = AddThemeAsset(assets, project.ThemeImages.BackgroundImage);
            manifest.Ui.Theme.WatermarkAsset = AddThemeAsset(assets, project.ThemeImages.Watermark);
        }

        if (project.Screenshots is { Count: > 0 })
        {
            manifest.Ui.Screenshots.Clear();
            var index = 1;
            foreach (var entry in project.Screenshots)
            {
                if (string.IsNullOrWhiteSpace(entry.SourcePath) || !File.Exists(entry.SourcePath))
                    continue;

                var safeName = PathTokens.SanitizeFolderName(Path.GetFileName(entry.SourcePath));
                var assetName = $"shot{index:00}_{safeName}";
                assets.Add(new PayloadAsset(assetName, entry.SourcePath));
                manifest.Ui.Screenshots.Add(new ScreenshotInfo
                {
                    AssetName = assetName,
                    Caption = string.IsNullOrWhiteSpace(entry.Caption) ? null : entry.Caption.Trim()
                });
                index++;
            }
        }

        return assets;
    }

    private static string? AddThemeAsset(List<PayloadAsset> assets, string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        var assetName = "theme_" + PathTokens.SanitizeFolderName(Path.GetFileName(sourcePath));
        assets.Add(new PayloadAsset(assetName, sourcePath));
        return assetName;
    }

    private static IReadOnlyList<string> ParseExcludePatterns(string? raw)
        => (raw ?? string.Empty)
            .Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Creates a System.Drawing-based BGRA rasterizer for <see cref="IconResourcePatcher"/>.
    /// </summary>
    private static IconResourcePatcher.Rasterizer? CreateIconRasterizer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return null;
        }

        var isIco = Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase);

        try
        {
            using var probeStream = new MemoryStream(bytes, writable: false);
            if (isIco)
            {
                using var _ = new Icon(probeStream);
            }
            else
            {
                using var _ = Image.FromStream(probeStream, useEmbeddedColorManagement: false, validateImageData: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException)
        {
            return null;
        }

        return (width, height) => Rasterize(bytes, isIco, width, height);
    }

    private static byte[] Rasterize(byte[] sourceBytes, bool isIco, int width, int height)
    {
        using var stream = new MemoryStream(sourceBytes, writable: false);

        if (isIco)
        {
            using var icon = new Icon(stream, width, height);
            using var iconBitmap = icon.ToBitmap();
            if (iconBitmap.Width == width &&
                iconBitmap.Height == height &&
                iconBitmap.PixelFormat == PixelFormat.Format32bppArgb)
            {
                return CopyBgraPixels(iconBitmap, width, height);
            }

            return ScaleToBgra(iconBitmap, width, height);
        }

        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
        return ScaleToBgra(image, width, height);
    }

    private static byte[] ScaleToBgra(Image source, int width, int height)
    {
        using var target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(target))
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(source, new Rectangle(0, 0, width, height));
        }

        return CopyBgraPixels(target, width, height);
    }

    private static byte[] CopyBgraPixels(Bitmap bitmap, int width, int height)
    {
        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = width * 4;
            var pixels = new byte[rowBytes * height];
            for (var y = 0; y < height; y++)
            {
                var srcPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                Marshal.Copy(srcPtr, pixels, y * rowBytes, rowBytes);
            }
            return pixels;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private sealed class BuilderProjectDto
    {
        public int ProjectVersion { get; set; }
        public InstallManifest? Manifest { get; set; }
        public string SourceDirectory { get; set; } = string.Empty;
        public string EngineTemplatePath { get; set; } = string.Empty;
        public string OutputSetupPath { get; set; } = string.Empty;
        public string? IconSourcePath { get; set; }
        public string? UninstallIconSourcePath { get; set; }
        public string? SetupIconSourcePath { get; set; }
        public string? LicenseSourcePath { get; set; }
        public string? BannerSourcePath { get; set; }
        public List<ScreenshotEntryDto> Screenshots { get; set; } = [];
        public ThemeImagePathsDto? ThemeImages { get; set; }
        public string? ExcludePatterns { get; set; }
    }

    private sealed record ScreenshotEntryDto(string SourcePath, string? Caption);

    private sealed class ThemeImagePathsDto
    {
        public string? HeaderImage { get; set; }
        public string? FullBackgroundImage { get; set; }
        public string? BackgroundImage { get; set; }
        public string? Watermark { get; set; }
    }
}
