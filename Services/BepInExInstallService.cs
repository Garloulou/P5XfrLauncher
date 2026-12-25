using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LauncherP5XFr.Helpers;
using LauncherP5XFr.Models;

namespace LauncherP5XFr.Services;

public interface IBepInExInstallService
{
    bool IsBepInExInstalled(string? gameDir);
    Task<(bool success, string message)> InstallBepInExAsync(
        string gameDir,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken ct = default);
}

public sealed class BepInExInstallService : IBepInExInstallService
{
    private static readonly Lazy<BepInExInstallService> _instance = new(() => new BepInExInstallService());
    public static BepInExInstallService Instance => _instance.Value;

    private readonly HttpClient _httpClient;
    private readonly IConfigService _configService;
    private readonly ILoggerService _logger;

    public BepInExInstallService() : this(ConfigService.Instance, LoggerService.Instance)
    {
    }

    public BepInExInstallService(IConfigService configService, ILoggerService logger)
    {
        _configService = configService;
        _logger = logger;

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "LauncherP5XFr");
    }

    private void ApplyGitHubApiHeaders(HttpRequestMessage request)
    {
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));

        if (!string.IsNullOrWhiteSpace(_configService.Config.GitHubToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _configService.Config.GitHubToken.Trim());
        }
    }

    public bool IsBepInExInstalled(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return false;

        // 1. Priority check in client/pc
        var clientPcDir = GameLocator.GetGameClientDirectory(gameDir);
        if (IsValidBepInExInstallation(clientPcDir))
            return true;

        // 2. Fallback check in root gameDir
        if (!string.Equals(clientPcDir, gameDir, StringComparison.OrdinalIgnoreCase) &&
            IsValidBepInExInstallation(gameDir))
            return true;

        return false;
    }

    private static bool IsValidBepInExInstallation(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;

        var hasWinhttp = File.Exists(Path.Combine(dir, "winhttp.dll")) ||
                         File.Exists(Path.Combine(dir, "winhttp.dll.disabled"));
        var hasDoorstop = File.Exists(Path.Combine(dir, "doorstop_config.ini"));
        var hasIl2CppCore = File.Exists(Path.Combine(dir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"));
        var hasCoreClr = File.Exists(Path.Combine(dir, "dotnet", "coreclr.dll"));
        var hasXUnity = File.Exists(Path.Combine(dir, "BepInEx", "plugins", "XUnity.AutoTranslator", "XUnity.AutoTranslator.Plugin.BepInEx-IL2CPP.dll")) ||
                        File.Exists(Path.Combine(dir, "BepInEx", "plugins", "XUnity.AutoTranslator", "XUnity.AutoTranslator.Plugin.Core.dll"));

        return hasWinhttp && hasDoorstop && hasIl2CppCore && hasCoreClr && hasXUnity;
    }

    public async Task<(bool success, string message)> InstallBepInExAsync(
        string gameDir,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return (false, "Dossier du jeu non configuré ou introuvable.");
        }

        var targetDir = GameLocator.GetGameClientDirectory(gameDir);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return (false, "Dossier client du jeu introuvable.");
        }

        if (!PathSecurityHelper.IsDirectoryWritable(targetDir))
        {
            return (false, $"Le dossier '{targetDir}' est protégé en écriture. Lancez le launcher en tant qu'administrateur ou modifiez les autorisations du dossier.");
        }

        var configuredRepo = _configService.Config.BepInExRepo?.Trim();
        var useStandardPipeline = string.IsNullOrWhiteSpace(configuredRepo) ||
                                  configuredRepo.Equals(AppConstants.DefaultBepInExRepo, StringComparison.OrdinalIgnoreCase) ||
                                  configuredRepo.Equals("Gyotre/P5X-Traduction-FR", StringComparison.OrdinalIgnoreCase) ||
                                  configuredRepo.Contains("P5X-Traduction", StringComparison.OrdinalIgnoreCase);

        try
        {
            string bepInExLabel;

            if (useStandardPipeline)
            {
                // 1. Download & extract BepInEx 6 Unity IL2CPP (win-x64)
                bepInExLabel = await InstallBepInEx6Il2CppAsync(targetDir, progress, ct).ConfigureAwait(false);
            }
            else
            {
                // Custom BepInEx repository override
                bepInExLabel = await InstallBepInExFromCustomRepoAsync(configuredRepo!, targetDir, progress, ct).ConfigureAwait(false);
            }

            // 2. Ensure XUnity.AutoTranslator (BepInEx-IL2CPP) is installed
            var xunityPluginPath = Path.Combine(targetDir, "BepInEx", "plugins", "XUnity.AutoTranslator", "XUnity.AutoTranslator.Plugin.BepInEx-IL2CPP.dll");
            var xunityLabel = (!useStandardPipeline && File.Exists(xunityPluginPath))
                ? "inclus"
                : await EnsureXUnityAutoTranslatorAsync(targetDir, progress, ct).ConfigureAwait(false);

            // 3. Clean up any stale winhttp.dll.disabled if winhttp.dll was freshly extracted
            CleanupDuplicateProxyFiles(targetDir);

            // 4. Configure BepInEx console & disk logging
            EnsureConsoleConfig(targetDir);

            // 5. Verify all required files are actually present on disk
            if (!IsValidBepInExInstallation(targetDir))
            {
                _logger.Error($"Installation BepInEx incomplète dans '{targetDir}' : fichiers critiques manquants après extraction.");
                return (false, "L'installation semble incomplète : certains fichiers requis de BepInEx IL2CPP ou XUnity.AutoTranslator sont manquants.");
            }

            var folderName = Path.GetFileName(targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var successMsg = $"BepInEx IL2CPP ({bepInExLabel}) et XUnity.AutoTranslator ({xunityLabel}) installés avec succès dans {folderName} !";
            _logger.Info(successMsg);
            progress?.Report(new DownloadProgressInfo(1, 1, 100, 0, "BepInEx IL2CPP et AutoTranslator installés avec succès !"));
            return (true, successMsg);
        }
        catch (OperationCanceledException)
        {
            return (false, "Installation annulée.");
        }
        catch (HttpRequestException httpEx)
        {
            _logger.Error("Erreur réseau lors du téléchargement de BepInEx.", httpEx);
            return (false, $"Erreur réseau lors du téléchargement : {httpEx.Message}. Vérifiez votre connexion Internet.");
        }
        catch (Exception ex)
        {
            _logger.Error("Erreur lors de l'installation de BepInEx.", ex);
            return (false, $"Erreur : {ex.Message}");
        }
    }

    private async Task<string> InstallBepInEx6Il2CppAsync(
        string targetDir,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken ct)
    {
        progress?.Report(new DownloadProgressInfo(0, 0, 2, 0, "Recherche de BepInEx 6 Unity IL2CPP (win-x64)..."));

        var (downloadUrl, expectedSize, versionLabel) = await ResolveBepInEx6Il2CppDownloadAsync(ct).ConfigureAwait(false);
        _logger.Info($"Source BepInEx 6 IL2CPP sélectionnée : {versionLabel} ({downloadUrl})");

        var tempZip = Path.Combine(Path.GetTempPath(), $"bepinex_il2cpp_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileWithProgressAsync(
                downloadUrl,
                expectedSize,
                tempZip,
                progress,
                0,
                60,
                $"BepInEx {versionLabel}",
                ct).ConfigureAwait(false);

            progress?.Report(new DownloadProgressInfo(0, 0, 62, 0, $"Extraction de BepInEx {versionLabel}..."));
            _logger.Info($"Extraction de BepInEx {versionLabel} dans '{targetDir}'...");

            var extractedCount = ExtractZipSafely(tempZip, targetDir);
            if (extractedCount == 0)
            {
                throw new InvalidOperationException("L'archive BepInEx téléchargée est vide ou invalide.");
            }

            return versionLabel;
        }
        finally
        {
            DeleteFileQuietly(tempZip);
        }
    }

    private async Task<(string url, long size, string label)> ResolveBepInEx6Il2CppDownloadAsync(CancellationToken ct)
    {
        // 1. Primary: BepInEx Bleeding Edge builds (builds.bepinex.dev) - no GitHub API rate limit, matches XUnity BE-704+
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AppConstants.DefaultBepInExBuildsUrl);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var match = Regex.Match(html, @"href=""([^""]*BepInEx-Unity\.IL2CPP-win-x64-([^""]*?)\.zip)""", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var href = match.Groups[1].Value;
                    var rawVersion = Uri.UnescapeDataString(match.Groups[2].Value);
                    var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? href
                        : $"https://builds.bepinex.dev{(href.StartsWith("/") ? href : "/" + href)}";

                    return (fullUrl, 0, rawVersion);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"Impossible de joindre builds.bepinex.dev ({ex.Message}), tentative via GitHub...");
        }

        // 2. Secondary: GitHub BepInEx/BepInEx releases (including prereleases like v6.0.0-pre.2)
        try
        {
            var apiUrl = $"https://api.github.com/repos/{AppConstants.DefaultBepInExRepo}/releases?per_page=15";
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            ApplyGitHubApiHeaders(req);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var releases = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.ListGitHubReleaseDto, ct).ConfigureAwait(false);
                if (releases != null)
                {
                    foreach (var rel in releases)
                    {
                        var asset = rel.Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"(?i)^BepInEx-Unity\.IL2CPP-win-x64-.*\.zip$"));
                        if (asset != null)
                        {
                            return (asset.BrowserDownloadUrl, asset.Size, rel.TagName);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"Requête API GitHub BepInEx échouée ({ex.Message}), utilisation du lien direct v6.0.0-pre.2...");
        }

        // 3. Tertiary fallback: direct v6.0.0-pre.2 release asset URL (no API rate limit)
        return (AppConstants.FallbackBepInExIl2CppUrl, 0, "v6.0.0-pre.2");
    }

    private async Task<string> InstallBepInExFromCustomRepoAsync(
        string repo,
        string targetDir,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken ct)
    {
        _logger.Info($"Recherche de BepInEx IL2CPP sur le dépôt personnalisé https://github.com/{repo}...");
        progress?.Report(new DownloadProgressInfo(0, 0, 2, 0, $"Recherche de BepInEx sur {repo}..."));

        var (assetUrl, assetSize, assetName, tagName) = await ResolveCustomRepoAssetAsync(repo, ct).ConfigureAwait(false);
        _logger.Info($"Asset BepInEx sélectionné : {assetName} ({tagName})");

        var tempZip = Path.Combine(Path.GetTempPath(), $"bepinex_custom_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileWithProgressAsync(assetUrl, assetSize, tempZip, progress, 0, 60, assetName, ct).ConfigureAwait(false);

            progress?.Report(new DownloadProgressInfo(0, 0, 62, 0, $"Extraction de {assetName}..."));
            var extractedCount = ExtractZipSafely(tempZip, targetDir);
            if (extractedCount == 0)
            {
                throw new InvalidOperationException($"L'archive '{assetName}' est vide ou invalide.");
            }

            return tagName;
        }
        finally
        {
            DeleteFileQuietly(tempZip);
        }
    }

    private async Task<(string url, long size, string name, string tag)> ResolveCustomRepoAssetAsync(string repo, CancellationToken ct)
    {
        // Try /releases (includes prereleases) then /releases/latest
        var apiUrls = new[]
        {
            $"https://api.github.com/repos/{repo}/releases?per_page=10",
            $"https://api.github.com/repos/{repo}/releases/latest"
        };

        foreach (var apiUrl in apiUrls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            ApplyGitHubApiHeaders(req);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                continue;

            var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            List<GitHubReleaseDto>? releases = null;

            if (apiUrl.EndsWith("/latest", StringComparison.OrdinalIgnoreCase))
            {
                var single = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.GitHubReleaseDto, ct).ConfigureAwait(false);
                if (single != null)
                    releases = new List<GitHubReleaseDto> { single };
            }
            else
            {
                releases = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.ListGitHubReleaseDto, ct).ConfigureAwait(false);
            }

            if (releases == null)
                continue;

            foreach (var rel in releases)
            {
                var asset = SelectBepInExAsset(rel.Assets);
                if (asset != null)
                {
                    return (asset.BrowserDownloadUrl, asset.Size, asset.Name, rel.TagName);
                }
            }
        }

        // Fallback to web redirect /releases/latest -> expanded_assets
        var (tag, assets) = await ResolveGitHubLatestAssetsViaWebAsync(repo, ct).ConfigureAwait(false);
        var webAsset = SelectBepInExAsset(assets);
        if (webAsset != null)
        {
            return (webAsset.BrowserDownloadUrl, webAsset.Size, webAsset.Name, tag);
        }

        throw new FileNotFoundException($"Aucune archive BepInEx IL2CPP win-x64 trouvée dans les releases de '{repo}'.");
    }

    private static GitHubAssetDto? SelectBepInExAsset(List<GitHubAssetDto> assets)
    {
        return assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"(?i)BepInEx-Unity\.IL2CPP-win-x64-.*\.zip"))
            ?? assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"(?i)IL2CPP.*win.*x64.*\.zip"))
            ?? assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"(?i)BepInEx_(?:win_)?x64_.*\.zip"))
            ?? assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"(?i)BepInEx.*x64.*\.zip"));
    }

    private async Task<string> EnsureXUnityAutoTranslatorAsync(
        string targetDir,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken ct)
    {
        var xunityPluginPath = Path.Combine(targetDir, "BepInEx", "plugins", "XUnity.AutoTranslator", "XUnity.AutoTranslator.Plugin.BepInEx-IL2CPP.dll");
        progress?.Report(new DownloadProgressInfo(0, 0, 65, 0, "Recherche de XUnity.AutoTranslator (BepInEx IL2CPP)..."));

        var (downloadUrl, expectedSize, versionLabel) = await ResolveXUnityIl2CppDownloadAsync(ct).ConfigureAwait(false);
        _logger.Info($"Source XUnity.AutoTranslator IL2CPP sélectionnée : {versionLabel} ({downloadUrl})");

        var tempZip = Path.Combine(Path.GetTempPath(), $"xunity_il2cpp_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileWithProgressAsync(
                downloadUrl,
                expectedSize,
                tempZip,
                progress,
                65,
                95,
                $"XUnity.AutoTranslator {versionLabel}",
                ct).ConfigureAwait(false);

            progress?.Report(new DownloadProgressInfo(0, 0, 97, 0, $"Extraction de XUnity.AutoTranslator {versionLabel}..."));
            _logger.Info($"Extraction de XUnity.AutoTranslator {versionLabel} dans '{targetDir}'...");

            var extractedCount = ExtractZipSafely(tempZip, targetDir);
            if (extractedCount == 0 || !File.Exists(xunityPluginPath))
            {
                throw new InvalidOperationException("L'extraction de XUnity.AutoTranslator (BepInEx IL2CPP) n'a pas produit les fichiers attendus.");
            }

            return versionLabel;
        }
        finally
        {
            DeleteFileQuietly(tempZip);
        }
    }

    private async Task<(string url, long size, string label)> ResolveXUnityIl2CppDownloadAsync(CancellationToken ct)
    {
        var repo = AppConstants.DefaultXUnityRepo;

        // 1. Try GitHub API first
        try
        {
            var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            ApplyGitHubApiHeaders(req);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var release = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.GitHubReleaseDto, ct).ConfigureAwait(false);
                var asset = release?.Assets.FirstOrDefault(a =>
                    Regex.IsMatch(a.Name, @"(?i)^XUnity\.AutoTranslator-BepInEx-IL2CPP-.*\.zip$"));
                if (release != null && asset != null)
                {
                    return (asset.BrowserDownloadUrl, asset.Size, release.TagName);
                }
            }
            else
            {
                _logger.Warn($"GitHub API XUnity a retourné {(int)resp.StatusCode} ({resp.StatusCode}), bascule vers la résolution web GitHub...");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"Échec API GitHub XUnity ({ex.Message}), bascule vers la résolution web GitHub...");
        }

        // 2. Fallback: GitHub web redirect /releases/latest -> expanded_assets/{tag} (no API rate limit)
        var (tag, assets) = await ResolveGitHubLatestAssetsViaWebAsync(repo, ct).ConfigureAwait(false);
        var webAsset = assets.FirstOrDefault(a =>
            Regex.IsMatch(a.Name, @"(?i)^XUnity\.AutoTranslator-BepInEx-IL2CPP-.*\.zip$"));

        if (webAsset != null)
        {
            return (webAsset.BrowserDownloadUrl, webAsset.Size, tag);
        }

        throw new FileNotFoundException($"Impossible de trouver le paquet XUnity.AutoTranslator-BepInEx-IL2CPP dans la release {tag} de {repo}.");
    }

    private async Task<(string tag, List<GitHubAssetDto> assets)> ResolveGitHubLatestAssetsViaWebAsync(string repo, CancellationToken ct)
    {
        var latestUrl = $"https://github.com/{repo}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, latestUrl);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var finalUri = resp.RequestMessage?.RequestUri?.AbsolutePath ?? "";
        var tag = finalUri.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "latest";

        var expandedUrl = $"https://github.com/{repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";
        using var assetsReq = new HttpRequestMessage(HttpMethod.Get, expandedUrl);
        using var assetsResp = await _httpClient.SendAsync(assetsReq, ct).ConfigureAwait(false);
        assetsResp.EnsureSuccessStatusCode();

        var html = await assetsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var assets = new List<GitHubAssetDto>();

        var matches = Regex.Matches(html, @"href=""(?:https://github\.com)?(/[^""]+/releases/download/[^""]+)""", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var relUrl = m.Groups[1].Value;
            var fileName = Uri.UnescapeDataString(relUrl.Split('/').LastOrDefault() ?? "");
            if (string.IsNullOrWhiteSpace(fileName))
                continue;

            assets.Add(new GitHubAssetDto
            {
                Name = fileName,
                BrowserDownloadUrl = "https://github.com" + relUrl,
                Size = 0
            });
        }

        return (tag, assets);
    }

    private async Task DownloadFileWithProgressAsync(
        string downloadUrl,
        long knownTotalBytes,
        string destinationFilePath,
        IProgress<DownloadProgressInfo>? progress,
        double progressStartPct,
        double progressEndPct,
        string label,
        CancellationToken ct)
    {
        progress?.Report(new DownloadProgressInfo(0, knownTotalBytes, progressStartPct, 0, $"Téléchargement de {label}..."));

        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = knownTotalBytes > 0
            ? knownTotalBytes
            : (response.Content.Headers.ContentLength ?? 0);

        using var contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var fileStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[81920];
        long bytesReceived = 0;
        int bytesRead;
        var stopwatch = Stopwatch.StartNew();
        var lastReport = DateTime.UtcNow;

        while ((bytesRead = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            bytesReceived += bytesRead;

            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(100))
            {
                lastReport = DateTime.UtcNow;
                var speed = bytesReceived / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
                var fraction = totalBytes > 0 ? Math.Clamp((double)bytesReceived / totalBytes, 0.0, 1.0) : 0.5;
                var pct = progressStartPct + (progressEndPct - progressStartPct) * fraction;
                var status = totalBytes > 0
                    ? $"{label} : {bytesReceived / (1024 * 1024.0):F1} / {totalBytes / (1024 * 1024.0):F1} Mo ({speed / (1024 * 1024.0):F1} Mo/s)"
                    : $"{label} : {bytesReceived / (1024 * 1024.0):F1} Mo ({speed / (1024 * 1024.0):F1} Mo/s)";
                progress?.Report(new DownloadProgressInfo(bytesReceived, totalBytes, pct, speed, status));
            }
        }

        progress?.Report(new DownloadProgressInfo(bytesReceived, totalBytes > 0 ? totalBytes : bytesReceived, progressEndPct, 0, $"{label} téléchargé."));
    }

    private static int ExtractZipSafely(string zipPath, string targetDir)
    {
        var extractedFiles = 0;
        using var archive = ZipFile.OpenRead(zipPath);

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")))
            {
                var safeDirPath = PathSecurityHelper.GetSafeExtractionPath(targetDir, entry.FullName);
                Directory.CreateDirectory(safeDirPath);
                continue;
            }

            var safeFilePath = PathSecurityHelper.GetSafeExtractionPath(targetDir, entry.FullName);
            var parentDir = Path.GetDirectoryName(safeFilePath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(safeFilePath, overwrite: true);
            extractedFiles++;
        }

        return extractedFiles;
    }

    private void CleanupDuplicateProxyFiles(string targetDir)
    {
        try
        {
            var winhttpActive = Path.Combine(targetDir, "winhttp.dll");
            var winhttpDisabled = Path.Combine(targetDir, "winhttp.dll.disabled");
            if (File.Exists(winhttpActive) && File.Exists(winhttpDisabled))
            {
                File.Delete(winhttpDisabled);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Note: Nettoyage de winhttp.dll.disabled ignoré : {ex.Message}");
        }
    }

    private void EnsureConsoleConfig(string targetDir)
    {
        try
        {
            var configDir = Path.Combine(targetDir, "BepInEx", "config");
            Directory.CreateDirectory(configDir);

            var cfgPath = Path.Combine(configDir, "BepInEx.cfg");
            var enabled = _configService.Config.EnableBepInExConsole;

            if (File.Exists(cfgPath))
            {
                var content = File.ReadAllText(cfgPath);
                var regex = new Regex(@"(\[Logging\.Console\][\s\S]*?Enabled\s*=\s*)(true|false)", RegexOptions.IgnoreCase);
                if (regex.IsMatch(content))
                {
                    content = regex.Replace(content, $"${{1}}{(enabled ? "true" : "false")}", 1);
                    File.WriteAllText(cfgPath, content);
                    return;
                }
            }

            var newConfig = $@"[Logging.Console]
Enabled = {(enabled ? "true" : "false")}
ShiftWindowPosition = false
StandardOutType = Everything

[Logging.Disk]
LogLevels = All
WriteUnityLog = true
";
            File.WriteAllText(cfgPath, newConfig);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Note: Impossible de configurer la console BepInEx : {ex.Message}");
        }
    }

    private static void DeleteFileQuietly(string filePath)
    {
        if (File.Exists(filePath))
        {
            try { File.Delete(filePath); } catch { }
        }
    }
}
