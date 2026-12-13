using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

class AppConfig
{
    public string AudDApiToken { get; set; } 
    public string LinksFileName { get; set; }
    public string DownloadFolderName { get; set; }
    public string LogFileName { get; set; }
    public string SongNamesFileName { get; set; }
    public string FailedLinksFileName { get; set; }
    public int DurationThresholdSeconds { get; set; }
    public string YtDlpExtraFlags { get; set; }
    // Shazam (shazamio) settings. Shazam needs no token.
    public bool UseShazam { get; set; } = true;
    public string PythonCommand { get; set; } = "python";
    public string ShazamScript { get; set; } = "shazam_recognize.py";
}

class Program
{
    private static AppConfig Config = new AppConfig();
    private static async Task EnsureDependenciesAsync(HttpClient client)
    {
        if (!IsCommandAvailable("yt-dlp"))
        {
            Log("[INFO]: 'yt-dlp' was not found. Downloading yt-dlp.exe...");
            try
            {
                string ytDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
                byte[] bytes = await client.GetByteArrayAsync(ytDlpUrl);
                await File.WriteAllBytesAsync("yt-dlp.exe", bytes);
                Log("[SUCCESS]: Successfully downloaded yt-dlp.exe.");
            }
            catch (Exception ex)
            {
                Log($"[ERROR]: Failed to download yt-dlp.exe automatically: {ex.Message}");
            }
        }

        if (!IsCommandAvailable("ffmpeg"))
        {
            Log("[INFO]: 'ffmpeg' was not found. Downloading FFmpeg package...");
            try
            {
                string ffmpegZipUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
                string tempZip = Path.Combine(Path.GetTempPath(), "ffmpeg_download.zip");

                byte[] zipBytes = await client.GetByteArrayAsync(ffmpegZipUrl);
                await File.WriteAllBytesAsync(tempZip, zipBytes);

                Log("[INFO]: Extracting ffmpeg.exe and ffprobe.exe...");
                using (var archive = ZipFile.OpenRead(tempZip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                            entry.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(entry.Name, overwrite: true);
                        }
                    }
                }

                if (File.Exists(tempZip)) File.Delete(tempZip);
                Log("[SUCCESS]: Successfully extracted ffmpeg.exe and ffprobe.exe.");
            }
            catch (Exception ex)
            {
                Log($"[ERROR]: Failed to download FFmpeg automatically: {ex.Message}");
            }
        }
    }

    private static bool IsCommandAvailable(string command)
    {
        // First check if file exists in local application folder
        if (File.Exists($"{command}.exe") || File.Exists(command))
            return true;

        // Fallback: Check if accessible via system PATH
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = command,
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            process?.WaitForExit();
            return process?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
    static async Task Main()
    {
        // If Debug starts the app in bin\Debug\net10.0, move to the project
        // folder. Then .env, links.txt and shazam_recognize.py are found.
        ResolveProjectFolder();
        LoadConfiguration();

        Log("=== STARTING SONG FINDER & YOUTUBE DOWNLOADER PROCESS ===");

        if (!File.Exists(Config.LinksFileName))
        {
            Log($"[INFO]: Configured links file '{Config.LinksFileName}' was missing. Created a new empty file.");
            File.WriteAllText(Config.LinksFileName, "links.txt"); // Creates an empty SongLinks.txt
            Console.WriteLine($"\nPlease add your URLs into '{Config.LinksFileName}' and run the application again.");
            return;
        }

        Directory.CreateDirectory(Config.DownloadFolderName);

        string fullPath = Path.GetFullPath(Config.LinksFileName);
        Log($"[DEBUG]: Working Directory: {Directory.GetCurrentDirectory()}");
        Log($"[DEBUG]: Full Path to Links File: {fullPath}");

        string[] urls = File.ReadAllLines(Config.LinksFileName);
        Log($"[DEBUG]: Found {urls.Length} line(s) in file.");
        using var client = new HttpClient();

        await EnsureDependenciesAsync(client);

        if (!File.Exists(Config.LinksFileName))
        {
            Log($"[INFO]: Configured links file '{Config.LinksFileName}' was missing. Created a new empty file.");
            File.WriteAllText(Config.LinksFileName, "");
            Console.WriteLine($"\nPlease add your URLs into '{Config.LinksFileName}' and run the application again.");
            return;
        }

        using var redirectHandler = new HttpClientHandler { AllowAutoRedirect = true };
        using var redirectClient = new HttpClient(redirectHandler);
        redirectClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

        TimeSpan threshold = TimeSpan.FromSeconds(Config.DurationThresholdSeconds);

        int totalLinks = urls.Count(u => !string.IsNullOrWhiteSpace(u));
        int downloadedByShazam = 0;
        int downloadedByAudD = 0;
        int downloadedFallback = 0;
        int skippedDuplicate = 0;
        int failedExtraction = 0;
        int failedNotIdentified = 0;
        int failedDownload = 0;
        int failedException = 0;
        var failReasons = new Dictionary<string, int>();
        // Songs already in SongNames.txt, and songs handled in this run.
        var downloadedSongs = LoadDownloadedSongQueries();
        void CountFailure(string reason)
        {
            failReasons[reason] = failReasons.TryGetValue(reason, out int n) ? n + 1 : 1;
        }

        foreach (var rawUrl in urls)
        {
            string url = rawUrl?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(url)) continue;

            Log("\n--------------------------------------------------");
            Log($"[RAW URL]: {url}");

            string processedUrl = await SanitizeUrlAsync(url, redirectClient);
            if (processedUrl != url)
            {
                Log($"[RESOLVED URL]: {processedUrl}");
            }

            TimeSpan clipDuration = await GetRemoteDurationAsync(processedUrl);
            Log($"[CLIP DURATION]: {clipDuration:mm\\:ss}");

            string tempFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mp3");

            try
            {
                string arguments = $"{Config.YtDlpExtraFlags} -x --audio-format mp3 -o \"{tempFile}\" \"{processedUrl}\"";
                Log($"[EXEC CLIP EXTRACTION]: yt-dlp {arguments}");

                var processInfo = new ProcessStartInfo
                {
                    FileName = "yt-dlp",
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var process = Process.Start(processInfo))
                {
                    string stdout = await process!.StandardOutput.ReadToEndAsync();
                    string stderr = await process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();

                    if (!string.IsNullOrWhiteSpace(stderr) && process.ExitCode != 0)
                        Log($"[yt-dlp STDERR]:\n{stderr.Trim()}");
                }

                if (!File.Exists(tempFile) || new FileInfo(tempFile).Length == 0)
                {
                    Log("[ERROR]: Audio extraction failed.");
                    failedExtraction++;
                    CountFailure("Failed audio extraction");
                    File.AppendAllText(Config.FailedLinksFileName, $"{url} => Failed audio extraction{Environment.NewLine}");
                    continue;
                }

                string? artist = null;
                string? title = null;
                string? matchedBy = null;

                // --- SHAZAM / shazamio (first try, free, no token) ---
                if (Config.UseShazam)
                {
                    Log("[SHAZAM REQUEST]: Asking Shazam (shazamio)...");
                    var shazamHit = await RecognizeWithShazamAsync(tempFile);
                    if (shazamHit != null)
                    {
                        artist = shazamHit.Value.Artist;
                        title = shazamHit.Value.Title;
                        matchedBy = "Shazam";
                    }
                }

                // --- AUDD (second try) ---
                if (matchedBy == null)
                {
                    Log("[AUDD REQUEST]: Uploading snippet to AudD...");
                    try
                    {
                        using var form = new MultipartFormDataContent();
                        using var fileStream = File.OpenRead(tempFile);
                        using var streamContent = new StreamContent(fileStream);

                        form.Add(new StringContent(Config.AudDApiToken), "api_token");
                        form.Add(new StringContent("spotify,apple_music"), "return");
                        form.Add(streamContent, "file", "audio.mp3");

                        var response = await client.PostAsync("https://api.audd.io/", form);
                        string jsonResponse = await response.Content.ReadAsStringAsync();

                        using var doc = JsonDocument.Parse(jsonResponse);
                        var root = doc.RootElement;

                        if (root.TryGetProperty("status", out var status) && status.GetString() == "success" &&
                            root.TryGetProperty("result", out var result) && result.ValueKind != JsonValueKind.Null)
                        {
                            artist = result.TryGetProperty("artist", out var a) ? a.GetString() : null;
                            title = result.TryGetProperty("title", out var t) ? t.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(artist) || !string.IsNullOrWhiteSpace(title)) matchedBy = "AudD";
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"[AUDD ERROR]: {ex.Message}");
                    }
                }

                if (matchedBy == null)
                {
                    Log("[NOT FOUND]: No match found in Shazam or AudD database.");
                }

                // --- MATCH FOUND (AudD or Shazam) ---
                if (matchedBy != null)
                {
                    string songQuery = $"{artist} - {title}";
                    Log($"[MATCH FOUND by {matchedBy}]: {songQuery}");

                    File.AppendAllText(Config.SongNamesFileName, $"{songQuery} (Source: {url})");
                    File.AppendAllText(Config.SongNamesFileName, Environment.NewLine);

                    Log($"[ACTION]: Searching YouTube for full track '{songQuery}'...");
                    if (downloadedSongs.Contains(songQuery.Trim()))
                    {
                        skippedDuplicate++;
                        Log("[SKIPPED DUPLICATE]: This song was already downloaded. Move to next link.");
                        continue;
                    }
                    string ytOutputTemplate = Path.Combine(Config.DownloadFolderName, "%(title)s.%(ext)s");
                    string ytArguments = $"{Config.YtDlpExtraFlags} -x --audio-format mp3 -o \"{ytOutputTemplate}\" \"ytsearch1:{songQuery}\"";

                    bool ytOk = await RunYtDlpAsync(ytArguments);
                    if (ytOk)
                    {
                        downloadedSongs.Add(songQuery.Trim());
                        if (matchedBy == "Shazam") downloadedByShazam++; else downloadedByAudD++;
                        Log($"[SUCCESS]: Downloaded full track from YouTube into '{Config.DownloadFolderName}/'");
                    }
                    else
                    {
                        failedDownload++;
                        CountFailure("Download from YouTube failed");
                        Log("[ERROR]: Download from YouTube failed.");
                        File.AppendAllText(Config.FailedLinksFileName, $"{url} => Download from YouTube failed{Environment.NewLine}");
                    }
                }
                // --- NO MATCH: long clips fall back to the source audio ---
                else
                {
                    if (clipDuration >= threshold)
                    {
                        Log($"[FALLBACK]: No match, but clip duration ({clipDuration:mm\\:ss}) is >= {threshold:mm\\:ss}. Downloading clip audio directly from source...");

                        string fallbackOutputTemplate = Path.Combine(Config.DownloadFolderName, "%(title)s.%(ext)s");
                        string fallbackArguments = $"{Config.YtDlpExtraFlags} -x --audio-format mp3 -o \"{fallbackOutputTemplate}\" \"{processedUrl}\"";

                        bool fallbackOk = await RunYtDlpAsync(fallbackArguments);
                        if (fallbackOk)
                        {
                            downloadedFallback++;
                            Log($"[SUCCESS]: Saved direct source audio into '{Config.DownloadFolderName}/'");
                        }
                        else
                        {
                            failedDownload++;
                            CountFailure("Download of source audio failed");
                            Log("[ERROR]: Download of source audio failed.");
                            File.AppendAllText(Config.FailedLinksFileName, $"{url} => Download of source audio failed{Environment.NewLine}");
                        }
                    }
                    else
                    {
                        Log($"[SKIPPED]: No match and clip is under {threshold:mm\\:ss}.");
                        failedNotIdentified++;
                        CountFailure($"Song not identified (Clip < {threshold:mm\\:ss})");
                        File.AppendAllText(Config.FailedLinksFileName, $"{url} => Song not identified (Clip < {threshold:mm\\:ss}){Environment.NewLine}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[EXCEPTION]: {ex.Message}");
                failedException++;
                CountFailure($"Exception: {ex.Message}");
                File.AppendAllText(Config.FailedLinksFileName, $"{url} => Exception: {ex.Message}{Environment.NewLine}");
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
        }

        int downloadedTotal = downloadedByShazam + downloadedByAudD + downloadedFallback;
        int failedTotal = failedExtraction + failedNotIdentified + failedDownload + failedException;
        int filesInFolder = Directory.Exists(Config.DownloadFolderName)
            ? Directory.GetFiles(Config.DownloadFolderName, "*", SearchOption.AllDirectories).Length
            : 0;

        Log("\n=== SUMMARY ===");
        Log($"Total links: {totalLinks}");
        Log($"Downloaded: {downloadedTotal}");
        Log($"  - Song found by Shazam: {downloadedByShazam}");
        Log($"  - Song found by AudD: {downloadedByAudD}");
        Log($"  - No song found, clip was long, source audio saved: {downloadedFallback}");
        Log($"Skipped same song (already downloaded): {skippedDuplicate}");
        Log($"Failed: {failedTotal}");
        Log($"  - Failed audio extraction: {failedExtraction}");
        Log($"  - Song not found and clip was short: {failedNotIdentified}");
        Log($"  - Download failed: {failedDownload}");
        Log($"  - Other error (exception): {failedException}");
        foreach (var pair in failReasons.OrderByDescending(p => p.Value))
        {
            Log($"  Failed reason: {pair.Key} = {pair.Value}");
        }
        Log($"Files now in '{Config.DownloadFolderName}/': {filesInFolder} (can be less than Downloaded if two links used the same file name)");
        Log($"Failed link details are in: {Config.FailedLinksFileName}");

        Log("\n=== PROCESS COMPLETED ===");
    }

    // Visual Studio Debug starts in bin\Debug\net10.0. Our files (.env,
    // links.txt, shazam_recognize.py) live in the project folder, which is
    // a few levels up. Walk up from the start folder (and from the exe
    // folder) until we find appsettings.json + links.txt markers, then
    // use that folder as the working directory.
    private static void ResolveProjectFolder()
    {
        string? found = FindProjectFolder(Directory.GetCurrentDirectory())
                     ?? FindProjectFolder(AppContext.BaseDirectory);
        if (found != null && !string.Equals(
                Path.GetFullPath(found), Path.GetFullPath(Directory.GetCurrentDirectory()),
                StringComparison.OrdinalIgnoreCase))
        {
            Directory.SetCurrentDirectory(found);
        }
    }

    private static string? FindProjectFolder(string? start)
    {
        if (string.IsNullOrWhiteSpace(start)) return null;
        var dir = new DirectoryInfo(Path.GetFullPath(start));
        for (int i = 0; i < 8 && dir != null; i++ )
        {
            bool hasConfig = File.Exists(Path.Combine(dir.FullName, "appsettings.json"));
            bool hasEnvOrLinks = File.Exists(Path.Combine(dir.FullName, ".env"))
                              || File.Exists(Path.Combine(dir.FullName, "links.txt"));
            bool inBin = dir.Name.Equals("net10.0", StringComparison.OrdinalIgnoreCase)
                      || dir.Parent?.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) == true
                      || dir.FullName.Contains(Path.Combine("bin", "Debug"), StringComparison.OrdinalIgnoreCase)
                      || dir.FullName.Contains(Path.Combine("bin", "Release"), StringComparison.OrdinalIgnoreCase);
            if (hasConfig && hasEnvOrLinks && !inBin) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static void LoadConfiguration()
    {
        string configFile = "appsettings.json";
        if (File.Exists(configFile))
        {
            try
            {
                string json = File.ReadAllText(configFile);
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsedConfig = JsonSerializer.Deserialize<AppConfig>(json, options);

                if (parsedConfig != null)
                {
                    // Fall back to defaults if any string property in JSON is missing or null
                    parsedConfig.LogFileName = string.IsNullOrWhiteSpace(parsedConfig.LogFileName) ? "process.log" : parsedConfig.LogFileName;
                    parsedConfig.LinksFileName = string.IsNullOrWhiteSpace(parsedConfig.LinksFileName) ? "SongLinks.txt" : parsedConfig.LinksFileName;
                    parsedConfig.DownloadFolderName = string.IsNullOrWhiteSpace(parsedConfig.DownloadFolderName) ? "DownloadedSongs" : parsedConfig.DownloadFolderName;
                    parsedConfig.SongNamesFileName = string.IsNullOrWhiteSpace(parsedConfig.SongNamesFileName) ? "SongNames.txt" : parsedConfig.SongNamesFileName;
                    parsedConfig.FailedLinksFileName = string.IsNullOrWhiteSpace(parsedConfig.FailedLinksFileName) ? "FailedLinks.txt" : parsedConfig.FailedLinksFileName;
                    parsedConfig.AudDApiToken ??= "";
                    parsedConfig.YtDlpExtraFlags ??= "";

                    Config = parsedConfig;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WARN]: Failed to parse 'appsettings.json'. Using default settings. Error: {ex.Message}");
            }
        }
        else
        {
            // Auto-generate a default appsettings.json if it doesn't exist yet
            string defaultJson = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configFile, defaultJson);
        }

        // Values in .env override values in appsettings.json.
        ApplyEnvOverrides();
    }

    private static Dictionary<string, string> LoadEnvFile()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(".env")) return values;
        foreach (string rawLine in File.ReadAllLines(".env"))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase)) line = line[7..].Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                value = value[1..^1];
            if (!string.IsNullOrWhiteSpace(key)) values[key] = value;
        }
        return values;
    }

    private static void ApplyEnvOverrides()
    {
        var env = LoadEnvFile();
        string? Get(params string[] names)
        {
            foreach (string name in names)
            {
                string? v = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(v)) return v;
                if (env.TryGetValue(name, out string? ev) && !string.IsNullOrWhiteSpace(ev)) return ev;
            }
            return null;
        }
        if (Get("AUDD_API_TOKEN", "AudDApiToken") is string token) Config.AudDApiToken = token;
        if (Get("LINKS_FILE_NAME", "LinksFileName") is string links) Config.LinksFileName = links;
        if (Get("DOWNLOAD_FOLDER_NAME", "DownloadFolderName") is string folder) Config.DownloadFolderName = folder;
        if (Get("LOG_FILE_NAME", "LogFileName") is string log) Config.LogFileName = log;
        if (Get("SONG_NAMES_FILE_NAME", "SongNamesFileName") is string songs) Config.SongNamesFileName = songs;
        if (Get("FAILED_LINKS_FILE_NAME", "FailedLinksFileName") is string failed) Config.FailedLinksFileName = failed;
        if (Get("YTDLP_EXTRA_FLAGS", "YtDlpExtraFlags") is string flags) Config.YtDlpExtraFlags = flags;
        if (Get("PYTHON_COMMAND", "PythonCommand") is string python) Config.PythonCommand = python;
        if (Get("SHAZAM_SCRIPT", "ShazamScript") is string script) Config.ShazamScript = script;
        string? useShazam = Get("USE_SHAZAM", "UseShazam");
        if (useShazam != null && bool.TryParse(useShazam, out bool useIt)) Config.UseShazam = useIt;
        string? duration = Get("DURATION_THRESHOLD_SECONDS", "DurationThresholdSeconds");
        if (duration != null && int.TryParse(duration, out int seconds)) Config.DurationThresholdSeconds = seconds;
        // If appsettings.json was missing, Config fields can still be null. Use safe defaults.
        Config.LogFileName = string.IsNullOrWhiteSpace(Config.LogFileName) ? "process.log" : Config.LogFileName;
        Config.LinksFileName = string.IsNullOrWhiteSpace(Config.LinksFileName) ? "links.txt" : Config.LinksFileName;
        Config.DownloadFolderName = string.IsNullOrWhiteSpace(Config.DownloadFolderName) ? "DownloadedSongs" : Config.DownloadFolderName;
        Config.SongNamesFileName = string.IsNullOrWhiteSpace(Config.SongNamesFileName) ? "SongNames.txt" : Config.SongNamesFileName;
        Config.FailedLinksFileName = string.IsNullOrWhiteSpace(Config.FailedLinksFileName) ? "FailedLinks.txt" : Config.FailedLinksFileName;
        Config.AudDApiToken ??= "";
        Config.YtDlpExtraFlags ??= "";
        Config.PythonCommand = string.IsNullOrWhiteSpace(Config.PythonCommand) ? "python" : Config.PythonCommand;
        Config.ShazamScript = string.IsNullOrWhiteSpace(Config.ShazamScript) ? "shazam_recognize.py" : Config.ShazamScript;
    }

    // Reads SongNames.txt lines: "Artist - Title (Source: url)"
    private static HashSet<string> LoadDownloadedSongQueries()
    {
        var songs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(Config.SongNamesFileName)) return songs;
            foreach (string line in File.ReadAllLines(Config.SongNamesFileName))
            {
                string trimmed = line.Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                int cut = trimmed.IndexOf(" (Source:", StringComparison.OrdinalIgnoreCase);
                string query = cut >= 0 ? trimmed[..cut].Trim() : trimmed;
                if (!string.IsNullOrWhiteSpace(query)) songs.Add(query);
            }
        }
        catch { }
        return songs;
    }

    private static void Log(string message)
    {
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        Console.WriteLine(entry);
        File.AppendAllText(Config.LogFileName, entry + Environment.NewLine);
    }

    private static async Task<string> SanitizeUrlAsync(string inputUrl, HttpClient redirectClient)
    {
        try
        {
            if (inputUrl.Contains("tiktok.com", StringComparison.OrdinalIgnoreCase))
            {
                var response = await redirectClient.GetAsync(inputUrl, HttpCompletionOption.ResponseHeadersRead);
                string finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? inputUrl;

                if (finalUrl.Contains("/photo/", StringComparison.OrdinalIgnoreCase))
                {
                    finalUrl = finalUrl.Replace("/photo/", "/video/", StringComparison.OrdinalIgnoreCase);
                }

                return finalUrl;
            }

            return inputUrl;
        }
        catch
        {
            return inputUrl;
        }
    }

    private static async Task<TimeSpan> GetRemoteDurationAsync(string url)
    {
        try
        {
            var processInfo = new ProcessStartInfo
            {
                FileName = "yt-dlp",
                Arguments = $"{Config.YtDlpExtraFlags} --print duration \"{url}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(processInfo);
            string output = await process!.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (double.TryParse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture, out double seconds))
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }
        catch
        {
            // Fallback if metadata lookup fails
        }

        return TimeSpan.Zero;
    }

    // Runs shazam_recognize.py with Python. Returns null if Python, shazamio,
    // or the script is missing, or if Shazam finds no match. Never throws.
    private static async Task<(string Artist, string Title)?> RecognizeWithShazamAsync(string audioFile)
    {
        string python = Config.PythonCommand;
        string script = Config.ShazamScript;
        if (!File.Exists(script))
        {
            Log($"[SHAZAM SKIPPED]: Script not found: {script}. Run the app from the project folder.");
            return null;
        }
        try
        {
            var processInfo = new ProcessStartInfo
            {
                FileName = python,
                Arguments = $"\"{script}\" \"{audioFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(processInfo);
            if (process == null) return null;
            string output = await process.StandardOutput.ReadToEndAsync();
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            output = output.Trim();
            int lastBrace = output.LastIndexOf('}');
            int firstBrace = output.IndexOf('{');
            if (firstBrace < 0 || lastBrace <= firstBrace)
            {
                Log($"[SHAZAM ERROR]: No result from the Shazam helper. Exit code: {process.ExitCode}. {error.Trim()}");
                if (process.ExitCode != 0 && error.Contains("install", StringComparison.OrdinalIgnoreCase))
                    Log("[SHAZAM ERROR]: Install Python 3.10+ and run: pip install -r requirements.txt");
                return null;
            }

            using var doc = JsonDocument.Parse(output[firstBrace..(lastBrace + 1)]);
            var root = doc.RootElement;
            bool found = root.TryGetProperty("found", out var f) && f.GetBoolean();
            if (!found)
            {
                if (root.TryGetProperty("error", out var e)) Log($"[SHAZAM ERROR]: {e.GetString()}");
                return null;
            }
            string artist = root.TryGetProperty("artist", out var a) ? a.GetString() ?? "Unknown Artist" : "Unknown Artist";
            string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "Unknown Title" : "Unknown Title";
            return (artist, title);
        }
        catch (Exception ex)
        {
            Log($"[SHAZAM SKIPPED]: Could not run Python ({python}). Install Python 3.10+, then run: pip install -r requirements.txt. Detail: {ex.Message}");
            return null;
        }
    }

    private static async Task<bool> RunYtDlpAsync(string arguments)
    {
        var processInfo = new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(processInfo);
        string stderr = await process!.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
        {
            Log($"[yt-dlp ERROR]: {stderr.Trim()}");
        }
        return process.ExitCode == 0;
    }


}