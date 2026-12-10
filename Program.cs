using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Qwen3AsrOllama;

internal static class Program
{
    private const int SampleRate = 16_000;
    private const int BytesPerSample = 2;
    private const int MaxChunkMs = 45_000;
    private const int MinChunkMs = 15_000;
    private const int WindowMs = 50;
    private const int StateVersion = 1;
    private const int DefaultMaxAttempts = 3;
    private const double DefaultRetryDelaySeconds = 2.0;

    private static readonly string[] SupportedExtensions =
        { ".m4a", ".mp3", ".wav", ".mp4", ".ogg", ".flac", ".aac", ".wma" };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static int _lastProgressLen;
    private static int _lastMergeProgressLen;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0 ||
            (!args[0].Equals("merge", StringComparison.OrdinalIgnoreCase) &&
             args.Contains("--help", StringComparer.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine(
                "Usage: qwen3-asr <file-or-directory> [--model <name>] [--endpoint <url>] [--retries <n>] [--retry-delay <seconds>] [--reset]");
            Console.Error.WriteLine(
                "  qwen3-asr merge <file-or-directory> [additional-input...] --output <path> [--overwrite] [--recursive]");
            Console.Error.WriteLine(
                "  default model    : frozenlab/qwen3-asr:1.7b");
            Console.Error.WriteLine(
                "  default endpoint : http://localhost:11434");
            Console.Error.WriteLine(
                "  default retries  : 3");
            Console.Error.WriteLine(
                "  default retry delay: 2 seconds");
            return args.Length == 0 ? 1 : 0;
        }

        if (args[0].Equals("merge", StringComparison.OrdinalIgnoreCase))
            return await RunMergeCommandAsync(args.Skip(1).ToArray());

        string input = args[0];
        string model = "frozenlab/qwen3-asr:1.7b";
        string endpoint = "http://localhost:11434";
        int maxAttempts = DefaultMaxAttempts;
        double retryDelaySeconds = DefaultRetryDelaySeconds;
        bool resetTask = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--model":
                    if (!TryGetOptionValue(args, ref i, "--model", out model))
                        return 1;
                    break;
                case "--endpoint":
                    if (!TryGetOptionValue(args, ref i, "--endpoint", out endpoint))
                        return 1;
                    break;
                case "--retries":
                    if (i + 1 >= args.Length ||
                        !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int retries) ||
                        retries < 1)
                    {
                        Console.Error.WriteLine("Invalid --retries value. Use an integer greater than or equal to 1.");
                        return 1;
                    }
                    i++;
                    maxAttempts = retries;
                    break;
                case "--retry-delay":
                    if (i + 1 >= args.Length ||
                        !double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double retryDelay) ||
                        retryDelay < 0)
                    {
                        Console.Error.WriteLine("Invalid --retry-delay value. Use a non-negative number of seconds.");
                        return 1;
                    }
                    i++;
                    retryDelaySeconds = retryDelay;
                    break;
                case "--reset":
                    resetTask = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {args[i]}");
                    return 1;
            }
        }

        List<string> files;
        try
        {
            files = DiscoverFiles(input).ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Discovery failed: {ex.Message}");
            return 1;
        }

        if (files.Count == 0)
        {
            Console.Error.WriteLine($"No supported audio files found under '{input}'.");
            return 1;
        }

        Console.WriteLine($"Model    : {model}");
        Console.WriteLine($"Endpoint : {endpoint}");
        Console.WriteLine($"Retries  : {maxAttempts} (base delay {retryDelaySeconds:0.0}s)");
        Console.WriteLine($"Files    : {files.Count}");
        Console.WriteLine(new string('-', 60));

        int failures = 0;
        var totalSw = Stopwatch.StartNew();

        for (int f = 0; f < files.Count; f++)
        {
            string file = files[f];
            Console.WriteLine();
            Console.WriteLine($"[{f + 1}/{files.Count}] {Path.GetFileName(file)}");
            var sw = Stopwatch.StartNew();

            bool completed = await ProcessFileAsync(
                Http,
                file,
                endpoint,
                model,
                maxAttempts,
                TimeSpan.FromSeconds(retryDelaySeconds),
                resetTask,
                sw);

            if (!completed)
            {
                failures++;
            }
        }

        Console.WriteLine();
        Console.WriteLine(new string('-', 60));
        Console.WriteLine($"Done in {totalSw.Elapsed:hh\\:mm\\:ss}. " +
                          $"{files.Count - failures} ok, {failures} failed.");
        return failures == 0 ? 0 : 2;
    }

    private static async Task<int> RunMergeCommandAsync(string[] args)
    {
        var inputs = new List<string>();
        string? outputPath = null;
        bool overwrite = false;
        bool recursive = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    PrintMergeUsage();
                    return 0;
                case "-o":
                case "--output":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine($"Missing value for {args[i]}.");
                        PrintMergeUsage();
                        return 1;
                    }
                    outputPath = args[++i];
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case "-r":
                case "--recursive":
                    recursive = true;
                    break;
                default:
                    if (args[i].StartsWith("-", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine($"Unknown merge option: {args[i]}");
                        PrintMergeUsage();
                        return 1;
                    }
                    inputs.Add(args[i]);
                    break;
            }
        }

        if (inputs.Count == 0)
        {
            Console.Error.WriteLine("Merge requires at least one input file or directory.");
            PrintMergeUsage();
            return 1;
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("Merge requires --output <path>.");
            PrintMergeUsage();
            return 1;
        }

        try
        {
            List<string> files = AudioMerger.DiscoverFiles(
                inputs,
                recursive,
                outputPath).ToList();

            Console.WriteLine($"Merge inputs: {files.Count}");
            foreach (string file in files)
                Console.WriteLine($"  {file}");
            Console.WriteLine($"Output      : {Path.GetFullPath(outputPath)}");

            AudioMerger.MergeResult result = await AudioMerger.MergeAsync(
                files,
                outputPath,
                overwrite,
                DrawMergeProgress);

            Console.WriteLine();
            Console.WriteLine(
                $"Merged successfully in {result.Elapsed:hh\\:mm\\:ss}: " +
                $"{Path.GetFullPath(outputPath)} ({FormatFileSize(result.OutputBytes)})");
            return 0;
        }
        catch (Exception ex) when (
            ex is ArgumentException
            or IOException
            or InvalidOperationException
            or NotSupportedException
            or Win32Exception)
        {
            Console.WriteLine();
            Console.Error.WriteLine($"Merge failed: {ex.Message}");
            return 2;
        }
    }

    private static void PrintMergeUsage()
    {
        Console.Error.WriteLine(
            "Usage: qwen3-asr merge <file-or-directory> [additional-input...] " +
            "--output <path> [--overwrite] [--recursive]");
        Console.Error.WriteLine(
            "  Inputs are processed in argument order; directory contents are sorted by name.");
        Console.Error.WriteLine(
            "  Supported inputs: m4a, mp3, wav, mp4, ogg, flac, aac, wma, opus, aiff, ac3, eac3, mka.");
        Console.Error.WriteLine(
            "  Supported outputs: m4a, mp3, wav, mp4, ogg, flac, aac, opus, wma, aiff, ac3, eac3, mka.");
    }

    private static string FormatFileSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{value:0.##} {units[unit]}");
    }

    private static void DrawMergeProgress(AudioMerger.MergeProgress progress)
    {
        int width = GetTerminalWidth();
        int barWidth = width switch
        {
            >= 120 => 24,
            >= 90 => 20,
            >= 70 => 16,
            >= 55 => 12,
            _ => 8
        };

        int filled = progress.Fraction >= 0
            ? (int)Math.Round(Math.Clamp(progress.Fraction, 0, 1) * barWidth)
            : 0;
        string bar = new string('#', filled) +
                     new string('-', barWidth - filled);

        string pct = progress.Fraction >= 0
            ? (progress.Fraction * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "--.-%";

        string elapsed = FormatCompactProgressTime(progress.Elapsed);
        string eta = progress.Eta.HasValue
            ? FormatCompactProgressTime(progress.Eta.Value)
            : "--:--";
        string estimatedTotal = progress.EstimatedTotal.HasValue
            ? FormatCompactProgressTime(progress.EstimatedTotal.Value)
            : "--:--";

        string line;
        if (width >= 110)
        {
            line =
                $"  [{bar}] {pct,5} | elapsed {elapsed} | ETA {eta} | " +
                $"est. {estimatedTotal} | {FormatFileSize(progress.OutputBytes)} | " +
                $"{FormatTransferRate(progress.BytesPerSecond)}";
        }
        else if (width >= 90)
        {
            line =
                $"  [{bar}] {pct,5} | elapsed {elapsed} | ETA {eta} | " +
                $"{FormatFileSize(progress.OutputBytes)}";
        }
        else if (width >= 70)
        {
            line =
                $"  [{bar}] {pct,5} | elapsed {elapsed} | ETA {eta}";
        }
        else if (width >= 55)
        {
            line = $"  [{bar}] {pct,5} | elapsed {elapsed}";
        }
        else
        {
            line = $"  [{bar}] {pct,5}";
        }

        int fitWidth = Math.Max(1, width - 1);
        if (line.Length > fitWidth)
            line = line[..fitWidth];

        int clearCount = Math.Max(0, _lastMergeProgressLen - line.Length);
        _lastMergeProgressLen = Math.Min(line.Length, fitWidth);

        Console.Write('\r');
        Console.Write(line);
        if (clearCount > 0)
            Console.Write(new string(' ', clearCount));
        Console.Write('\r');
    }

    private static int GetTerminalWidth()
    {
        try
        {
            if (!Console.IsOutputRedirected)
                return Math.Clamp(Console.WindowWidth, 20, 240);
        }
        catch (IOException)
        {
            // Use the safe default below for redirected or unavailable consoles.
        }
        catch (InvalidOperationException)
        {
            // Use the safe default below for redirected or unavailable consoles.
        }

        return 110;
    }

    private static string FormatCompactProgressTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;

        int hours = (int)time.TotalHours;
        if (hours > 0)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{hours}:{time.Minutes:00}:{time.Seconds:00}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{time.Minutes:00}:{time.Seconds:00}");
    }

    private static string FormatTransferRate(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024d * 1024d)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{bytesPerSecond / (1024d * 1024d):0.##} MB/s");
        }

        if (bytesPerSecond >= 1024d)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{bytesPerSecond / 1024d:0.##} KB/s");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{bytesPerSecond:0} B/s");
    }

    internal static async Task<bool> ProcessFileAsync(
        HttpClient http,
        string file,
        string endpoint,
        string model,
        int maxAttempts,
        TimeSpan retryDelay,
        bool resetTask,
        Stopwatch sw)
    {
        string srtPath = Path.ChangeExtension(file, ".srt");

        try
        {
            Console.Write("  Decoding audio via ffmpeg... ");
            byte[] pcm = LoadAs16kMonoPcm(file);
            double durationSec = (double)pcm.Length / (SampleRate * BytesPerSample);
            Console.WriteLine($"{durationSec:0.0}s");

            if (pcm.Length == 0)
            {
                WriteSrt(srtPath, new List<Segment>());
                Console.WriteLine("  Skipped: empty audio stream.");
                return true;
            }

            var chunks = BuildTimelineChunks(pcm);
            Console.WriteLine($"  Chunks  : {chunks.Count} " +
                              $"({string.Join(", ", chunks.Select(c => $"{c.EndMs - c.StartMs}ms"))})");

            string statePath = GetTaskStatePath(file);
            string fingerprint = GetSourceFingerprint(file);
            string taskId = GetTaskId(file, fingerprint, endpoint, model);
            string fallbackStatePath = GetFallbackTaskStatePath(file, taskId);

            if (resetTask)
            {
                foreach (string pathToReset in new[] { statePath, fallbackStatePath })
                {
                    try
                    {
                        if (File.Exists(pathToReset)) File.Delete(pathToReset);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        Console.WriteLine($"  WARNING: could not reset task state '{pathToReset}': {ex.Message}");
                    }
                }
                Console.WriteLine("  Task state reset.");
            }

            TaskState? state = null;
            if (!resetTask)
            {
                foreach (string candidatePath in GetCompatibleTaskStatePaths(file, statePath, fallbackStatePath).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(candidatePath)) continue;
                    try
                    {
                        state = LoadTaskState(candidatePath);
                        bool sameSource = state.SourceFingerprint == fingerprint ||
                                          string.Equals(
                                              NormalizePath(state.SourcePath),
                                              NormalizePath(file),
                                              StringComparison.OrdinalIgnoreCase);
                        if (state.StateVersion == StateVersion &&
                            sameSource &&
                            state.Model == model &&
                            state.Endpoint == endpoint &&
                            state.Chunks.Count > 0 &&
                            !HasInvalidTimeline(state))
                        {
                            statePath = candidatePath;
                            break;
                        }

                        state = null;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  WARNING: could not read task state '{candidatePath}': {ex.Message}");
                    }
                }
            }
            if (state != null &&
                (state.StateVersion != StateVersion ||
                 state.SourceFingerprint != fingerprint ||
                 state.Model != model ||
                 state.Endpoint != endpoint ||
                 state.Chunks.Count == 0 ||
                 HasInvalidTimeline(state)))
            {
                Console.WriteLine("  Previous task state is invalid or does not match this source/model configuration; starting a new task.");
                state = null;
            }

            if (state == null)
            {
                state = CreateTaskState(file, fingerprint, endpoint, model, pcm);
                Console.WriteLine($"  Task    : {state.TaskId}");
                statePath = SaveTaskState(statePath, state, true);
            }
            else
            {
                state.Status = "in_progress";
                state.UpdatedUtc = DateTimeOffset.UtcNow;
                Console.WriteLine($"  Resuming task {state.TaskId}");
                statePath = SaveTaskState(statePath, state, true);
            }

            srtPath = WriteSrt(srtPath, GetDoneSegments(state), state.TaskId);

            _lastProgressLen = 0;
            foreach (ChunkState chunk in state.Chunks.ToList())
            {
                if (chunk.Status == "done") continue;

                await ProcessChunkAsync(
                    http,
                    state,
                    chunk,
                    pcm,
                    endpoint,
                    model,
                    statePath,
                    srtPath,
                    maxAttempts,
                    retryDelay,
                    sw);
            }

            var doneSegments = GetDoneSegments(state);
            srtPath = WriteSrt(srtPath, doneSegments, state.TaskId);

            bool hasFailures = state.Chunks.Any(c => c.Status == "failed");
            state.Status = hasFailures ? "partial" : "completed";
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            statePath = SaveTaskState(statePath, state, true);

            Console.WriteLine();
            int doneCount = doneSegments.Count;
            Console.WriteLine($"  Output  : {srtPath}  ({doneCount} lines, {sw.Elapsed:hh\\:mm\\:ss})");
            if (hasFailures)
            {
                int failedCount = state.Chunks.Count(c => c.Status == "failed");
                Console.WriteLine($"  PARTIAL : {failedCount} chunk(s) could not be transcribed.");
                Console.WriteLine($"  State   : {statePath}");
                Console.WriteLine("  Rerun the same command to retry only the unfinished chunks.");
            }
            else
            {
                Console.WriteLine($"  State   : completed ({statePath})");
            }

            return !hasFailures;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"  ERROR: {ex.Message}");
            return false;
        }
    }

    private static TaskState CreateTaskState(
        string file,
        string fingerprint,
        string endpoint,
        string model,
        byte[] pcm)
    {
        var chunks = BuildTimelineChunks(pcm);
        var stateChunks = new List<ChunkState>(chunks.Count);

        for (int i = 0; i < chunks.Count; i++)
        {
            Chunk chunk = chunks[i];
            stateChunks.Add(new ChunkState
            {
                Id = $"c{i:D4}-{chunk.StartMs}-{chunk.EndMs}",
                StartMs = chunk.StartMs,
                EndMs = chunk.EndMs,
                Status = "pending",
                Text = string.Empty,
                Attempts = 0
            });
        }

        return new TaskState
        {
            TaskId = GetTaskId(file, fingerprint, endpoint, model),
            StateVersion = StateVersion,
            SourcePath = Path.GetFullPath(file),
            SourceFingerprint = fingerprint,
            Endpoint = endpoint,
            Model = model,
            DurationMs = (int)((long)pcm.Length * 1000 / (SampleRate * BytesPerSample)),
            Status = "in_progress",
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            Chunks = stateChunks
        };
    }

    internal static string GetTaskId(string file, string fingerprint, string endpoint, string model)
    {
        string canonicalPath = Path.GetFullPath(file);
        if (OperatingSystem.IsWindows()) canonicalPath = canonicalPath.Replace('/', '\\').ToUpperInvariant();
        string input = string.Join("\n", canonicalPath, fingerprint, endpoint, model);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).Substring(0, 12).ToLowerInvariant();
    }

    internal static string GetSourceFingerprint(string file)
    {
        var fullPath = Path.GetFullPath(file);
        var info = new FileInfo(fullPath);
        if (OperatingSystem.IsWindows())
            fullPath = fullPath.Replace('/', '\\').ToUpperInvariant();
        return $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    internal static string GetTaskStatePath(string file) =>
        Path.GetFullPath(file) + ".qwen3-asr.json";

    internal static string NormalizePath(string path)
    {
        try
        {
            string normalized = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
                normalized = normalized.Replace('/', '\\').ToUpperInvariant();
            return normalized;
        }
        catch
        {
            if (OperatingSystem.IsWindows())
                return path.Replace('/', '\\').ToUpperInvariant();
            return path;
        }
    }

    internal static string GetFallbackTaskStatePath(string file, string taskId)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string folder = Path.Combine(appData, "V2TConvertor", "tasks", taskId);
        return Path.Combine(folder, Path.GetFileName(file) + ".qwen3-asr.json");
    }

    internal static string GetFallbackSrtPath(string file, string taskId)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string folder = Path.Combine(appData, "V2TConvertor", "output", taskId);
        return Path.Combine(folder, Path.ChangeExtension(Path.GetFileName(file), ".srt"));
    }

    internal static IEnumerable<string> GetCompatibleTaskStatePaths(
        string file,
        string sourceStatePath,
        string fallbackStatePath)
    {
        yield return sourceStatePath;
        yield return fallbackStatePath;

        string sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();
        string sourceName = Path.GetFileName(file);
        if (Directory.Exists(sourceDirectory))
        {
            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(
                    sourceDirectory,
                    "*" + sourceName + ".qwen3-asr.json",
                    SearchOption.TopDirectoryOnly).ToArray();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                candidates = Array.Empty<string>();
            }

            foreach (string candidate in candidates)
                yield return candidate;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string fallbackRoot = Path.Combine(appData, "V2TConvertor", "tasks");
        if (Directory.Exists(fallbackRoot))
        {
            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(
                    fallbackRoot,
                    sourceName + ".qwen3-asr.json",
                    SearchOption.AllDirectories).ToArray();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                candidates = Array.Empty<string>();
            }

            foreach (string candidate in candidates)
                yield return candidate;
        }
    }

    internal static TaskState LoadTaskState(string statePath)
    {
        string json = File.ReadAllText(statePath);
        return JsonSerializer.Deserialize<TaskState>(json)
            ?? throw new InvalidDataException("Task state JSON was empty.");
    }

    internal static void SaveTaskState(string statePath, TaskState state)
    {
        _ = SaveTaskState(statePath, state, true);
    }

    internal static string SaveTaskState(string statePath, TaskState state, bool reportFallback)
    {
        state.UpdatedUtc = DateTimeOffset.UtcNow;
        var options = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        string json = JsonSerializer.Serialize(state, options);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            TryAtomicWriteWithRetry(statePath, json, encoding, 5, 100);
            return statePath;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            string fallbackPath = GetFallbackTaskStatePath(state.SourcePath, state.TaskId);
            try
            {
                TryAtomicWriteWithRetry(fallbackPath, json, encoding, 5, 100);
            }
            catch (Exception fallbackEx)
            {
                if (reportFallback)
                {
                    Console.WriteLine();
                    Console.WriteLine($"  WARNING: task state could not be written: {fallbackEx.Message}");
                }
                return statePath;
            }
            if (reportFallback)
            {
                Console.WriteLine();
                Console.WriteLine($"  WARNING: task state could not be written beside the source ({ex.Message})");
                Console.WriteLine($"  Fallback state: {fallbackPath}");
            }
            return fallbackPath;
        }
    }

    internal static void TryAtomicWriteWithRetry(
        string destinationPath,
        string content,
        Encoding encoding,
        int attempts,
        int delayMilliseconds)
    {
        UnauthorizedAccessException? lastAccessError = null;
        IOException? lastIoError = null;
        string? temporaryPath = null;
        try
        {
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    string directory = Path.GetDirectoryName(destinationPath) ?? Directory.GetCurrentDirectory();
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(temporaryPath, content, encoding);
                    File.Move(temporaryPath, destinationPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    if (ex is UnauthorizedAccessException accessError)
                        lastAccessError = accessError;
                    else
                        lastIoError = (IOException)ex;

                    if (File.Exists(temporaryPath))
                    {
                        try { File.Delete(temporaryPath); } catch { }
                    }

                    if (attempt < attempts)
                        Thread.Sleep(delayMilliseconds * attempt);
                }
            }
        }
        finally
        {
            if (temporaryPath != null && File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }

        if (lastAccessError != null)
            throw new UnauthorizedAccessException(
                $"Could not write '{destinationPath}' after {attempts} attempts.",
                lastAccessError);

        throw new IOException(
            $"Could not write '{destinationPath}' after {attempts} attempts.",
            lastIoError);
    }

    private static async Task ProcessChunkAsync(
        HttpClient http,
        TaskState state,
        ChunkState chunk,
        byte[] pcm,
        string endpoint,
        string model,
        string statePath,
        string srtPath,
        int maxAttempts,
        TimeSpan retryDelay,
        Stopwatch sw)
    {
        if (chunk.Status == "done") return;

        int durationMs = chunk.EndMs - chunk.StartMs;
        try
        {
            byte[] chunkPcm = ExtractPcm(pcm, chunk.StartMs, chunk.EndMs);
            if (chunkPcm.Length == 0)
                throw new InvalidDataException($"Chunk {chunk.Id} has no PCM data.");

            int startPosition = state.Chunks.FindIndex(c => ReferenceEquals(c, chunk));
            int currentChunk = startPosition >= 0
                ? startPosition + 1
                : state.Chunks.Count(c => c.Status == "done") + 1;
            DrawProgressBar(
                state.Chunks.Count(c => c.Status == "done"),
                state.Chunks.Count,
                sw.Elapsed,
                chunk.StartMs,
                currentChunk,
                chunk.Id);

            string wavBase64 = EncodeToWavBase64(chunkPcm);
            string text = await TranscribeChunkWithRetryAsync(
                http,
                endpoint,
                model,
                wavBase64,
                maxAttempts,
                retryDelay,
                (attempt, error) =>
                {
                    chunk.Attempts = attempt;
                    chunk.LastAttemptUtc = DateTimeOffset.UtcNow;
                    chunk.LastError = error?.Message;
                    statePath = SaveTaskState(statePath, state, false);
                });

            chunk.Status = "done";
            chunk.Text = text;
            chunk.LastError = null;
            statePath = SaveTaskState(statePath, state, false);
            srtPath = WriteSrt(srtPath, GetDoneSegments(state), state.TaskId);
            int endPosition = state.Chunks.FindIndex(c => ReferenceEquals(c, chunk));
            int completedChunk = endPosition >= 0
                ? endPosition + 1
                : state.Chunks.Count(c => c.Status == "done");
            DrawProgressBar(
                state.Chunks.Count(c => c.Status == "done"),
                state.Chunks.Count,
                sw.Elapsed,
                chunk.EndMs,
                completedChunk);
        }
        catch (Exception ex)
        {
            if (durationMs >= 10_000 && CanAdaptivelySplit(ex))
            {
                int splitSample = FindQuietSplitSample(pcm, chunk.StartMs, chunk.EndMs);
                int splitMs = SamplesToMilliseconds(splitSample);
                if (splitMs > chunk.StartMs + 5_000 &&
                    splitMs < chunk.EndMs - 5_000)
                {
                    DrawStatusLine(
                        $"  Splitting chunk {chunk.Id} at " +
                        $"{FormatCompactProgressTime(TimeSpan.FromMilliseconds(splitMs))}: " +
                        $"{ex.Message}");

                    var left = new ChunkState
                    {
                        Id = chunk.Id + "-a",
                        StartMs = chunk.StartMs,
                        EndMs = splitMs,
                        Status = "pending",
                        Text = string.Empty,
                        Attempts = 0
                    };
                    var right = new ChunkState
                    {
                        Id = chunk.Id + "-b",
                        StartMs = splitMs,
                        EndMs = chunk.EndMs,
                        Status = "pending",
                        Text = string.Empty,
                        Attempts = 0
                    };

                    int position = state.Chunks.FindIndex(c => c.Id == chunk.Id);
                    if (position >= 0)
                    {
                        state.Chunks.RemoveAt(position);
                        state.Chunks.Insert(position, left);
                        state.Chunks.Insert(position + 1, right);
                        statePath = SaveTaskState(statePath, state, false);
                        srtPath = WriteSrt(srtPath, GetDoneSegments(state), state.TaskId);

                        await ProcessChunkAsync(
                            http, state, left, pcm, endpoint, model, statePath, srtPath, maxAttempts, retryDelay, sw);
                        await ProcessChunkAsync(
                            http, state, right, pcm, endpoint, model, statePath, srtPath, maxAttempts, retryDelay, sw);
                        return;
                    }
                }
            }

            chunk.Status = "failed";
            chunk.LastError = ex.Message;
            statePath = SaveTaskState(statePath, state, false);
            Console.WriteLine();
            Console.WriteLine($"  Failed chunk {chunk.Id} ({FormatHms(TimeSpan.FromMilliseconds(chunk.StartMs))}-{FormatHms(TimeSpan.FromMilliseconds(chunk.EndMs))}): {ex.Message}");
        }
    }

    internal static async Task<string> TranscribeChunkWithRetryAsync(
        HttpClient http,
        string endpoint,
        string model,
        string wavBase64,
        int maxAttempts,
        TimeSpan retryDelay,
        Action<int, Exception?>? onAttempt = null)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            onAttempt?.Invoke(attempt, null);
            try
            {
                return await TranscribeChunkAsync(http, endpoint, model, wavBase64);
            }
            catch (Exception ex)
            {
                lastError = ex;
                onAttempt?.Invoke(attempt, ex);

                if (IsRepeatLimitFailure(ex) ||
                    ex is TaskCanceledException or TimeoutException)
                    break;

                if (attempt >= maxAttempts || !IsRetryable(ex))
                    break;

                double multiplier = Math.Pow(2, attempt - 1);
                TimeSpan delay = TimeSpan.FromMilliseconds(
                    Math.Min(retryDelay.TotalMilliseconds * multiplier, 30_000));
                if (delay > TimeSpan.Zero)
                {
                    DrawStatusLine(
                        $"  Retry {attempt + 1}/{maxAttempts} in " +
                        $"{delay.TotalSeconds:0.0}s: {ex.Message}");
                    await Task.Delay(delay);
                }
            }
        }

        throw new InvalidOperationException(
            $"Chunk transcription failed after {maxAttempts} attempt(s): {lastError?.Message}",
            lastError);
    }

    private static bool IsRetryable(Exception ex)
    {
        if (ex is TaskCanceledException or TimeoutException or JsonException or InvalidOperationException)
            return true;

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is null) return true;
            return httpEx.StatusCode is HttpStatusCode.RequestTimeout or
                   HttpStatusCode.TooManyRequests or
                   HttpStatusCode.InternalServerError or
                   HttpStatusCode.BadGateway or
                   HttpStatusCode.ServiceUnavailable or
                   HttpStatusCode.GatewayTimeout;
        }

        return ex is IOException;
    }

    private static bool IsRepeatLimitFailure(Exception ex)
    {
        string message = ex.Message.ToLowerInvariant();
        return message.Contains("repeat limit", StringComparison.Ordinal) ||
               message.Contains("prediction aborted", StringComparison.Ordinal);
    }

    private static bool CanAdaptivelySplit(Exception ex)
    {
        if (ex.InnerException != null)
            ex = ex.InnerException;

        if (ex is TaskCanceledException or TimeoutException or JsonException)
            return true;

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is null) return true;
            return httpEx.StatusCode is (HttpStatusCode)413 or
                   HttpStatusCode.BadRequest or
                   HttpStatusCode.UnprocessableEntity or
                   HttpStatusCode.InternalServerError or
                   HttpStatusCode.BadGateway or
                   HttpStatusCode.ServiceUnavailable or
                   HttpStatusCode.GatewayTimeout;
        }

        return ex is IOException;
    }

    private static byte[] ExtractPcm(byte[] pcm, int startMs, int endMs)
    {
        int totalSamples = pcm.Length / BytesPerSample;
        int startSample = Math.Clamp(MillisecondsToSamples(startMs), 0, totalSamples);
        int endSample = Math.Clamp(MillisecondsToSamples(endMs), startSample, totalSamples);
        int sampleCount = endSample - startSample;
        var slice = new byte[sampleCount * BytesPerSample];
        Buffer.BlockCopy(pcm, startSample * BytesPerSample, slice, 0, slice.Length);
        return slice;
    }

    internal static int SamplesToMilliseconds(int samples)
    {
        if (samples <= 0) return 0;
        long milliseconds = (long)samples * 1000 / SampleRate;
        return milliseconds > int.MaxValue ? int.MaxValue : (int)milliseconds;
    }

    internal static int MillisecondsToSamples(int milliseconds)
    {
        if (milliseconds <= 0) return 0;
        long samples = (long)milliseconds * SampleRate / 1000;
        return samples > int.MaxValue ? int.MaxValue : (int)samples;
    }

    private static bool HasInvalidTimeline(TaskState state)
    {
        if (state.DurationMs < 0 || state.Chunks.Count == 0)
            return true;

        int previousEnd = 0;
        foreach (ChunkState chunk in state.Chunks)
        {
            if (chunk.StartMs < previousEnd ||
                chunk.StartMs < 0 ||
                chunk.EndMs <= chunk.StartMs)
            {
                return true;
            }

            previousEnd = chunk.EndMs;
        }

        return false;
    }

    private static int FindQuietSplitSample(byte[] pcm, int startMs, int endMs)
    {
        int totalSamples = pcm.Length / BytesPerSample;
        int startSample = Math.Clamp(MillisecondsToSamples(startMs), 0, totalSamples);
        int endSample = Math.Clamp(MillisecondsToSamples(endMs), startSample, totalSamples);
        int durationSamples = endSample - startSample;
        if (durationSamples <= 1) return startSample + durationSamples / 2;

        int midpoint = startSample + durationSamples / 2;
        int windowSamples = SampleRate * WindowMs / 1000;
        int searchRadius = Math.Min(SampleRate * 5, durationSamples / 4);
        int first = Math.Clamp(midpoint - searchRadius, startSample + windowSamples, endSample - windowSamples);
        int last = Math.Clamp(midpoint + searchRadius, startSample + windowSamples, endSample - windowSamples);
        if (first > last)
        {
            first = Math.Clamp(midpoint, startSample, endSample);
            last = first;
        }

        int bestSplit = midpoint;
        double bestEnergy = double.MaxValue;
        for (int w = last; w >= first; w -= windowSamples)
        {
            int winStart = w - windowSamples;
            if (winStart < startSample) winStart = startSample;
            double energy = Rms(pcm, winStart, w);
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                bestSplit = w;
            }
        }

        return Math.Clamp(bestSplit, startSample + 1, endSample - 1);
    }

    internal static List<Segment> GetDoneSegments(TaskState state)
    {
        return state.Chunks
            .Where(c => c.Status == "done")
            .OrderBy(c => c.StartMs)
            .ThenBy(c => c.EndMs)
            .Select(c => new Segment(c.StartMs, c.EndMs, c.Text))
            .ToList();
    }

    internal static IEnumerable<string> DiscoverFiles(string input)
    {
        if (File.Exists(input))
        {
            if (IsSupported(input)) yield return Path.GetFullPath(input);
            else throw new NotSupportedException($"Unsupported extension: {Path.GetExtension(input)}");
            yield break;
        }

        if (!Directory.Exists(input))
            throw new DirectoryNotFoundException(input);

        foreach (string file in Directory.EnumerateFiles(input, "*", SearchOption.TopDirectoryOnly)
                                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (IsSupported(file)) yield return Path.GetFullPath(file);
        }
    }

    internal static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static bool TryGetOptionValue(
        string[] args,
        ref int index,
        string optionName,
        out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length)
        {
            Console.Error.WriteLine($"Missing value for {optionName}.");
            return false;
        }

        value = args[++index];
        if (value.StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Missing value for {optionName}.");
            value = string.Empty;
            index--;
            return false;
        }

        return true;
    }

    internal static byte[] LoadAs16kMonoPcm(string inputPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveFfmpegExecutable(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(SampleRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("pipe:1");

        using var proc = new Process { StartInfo = psi };

        try
        {
            proc.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "ffmpeg is not available. Install ffmpeg and add it to PATH.", ex);
        }

        Task<string> errTask = proc.StandardError.ReadToEndAsync();

        using var ms = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit();
        string stderr = errTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                $"ffmpeg exited with {proc.ExitCode}: {stderr.Trim()}");

        return ms.ToArray();
    }

    internal static string ResolveFfmpegExecutable()
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(directory.Trim(), OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                if (File.Exists(candidate)) return candidate;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string winGetLink = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WinGet",
                "Links",
                "ffmpeg.exe");
            if (File.Exists(winGetLink)) return winGetLink;
        }

        return "ffmpeg";
    }

    internal static List<Chunk> BuildTimelineChunks(byte[] pcm)
    {
        int totalSamples = pcm.Length / BytesPerSample;
        int windowSamples = SampleRate * WindowMs / 1000;
        int maxSamples = SampleRate * MaxChunkMs / 1000;
        int minSamples = SampleRate * MinChunkMs / 1000;

        var chunks = new List<Chunk>();
        int pos = 0;

        while (pos < totalSamples)
        {
            int remaining = totalSamples - pos;
            int end;

            if (remaining <= maxSamples)
            {
                end = totalSamples;
            }
            else
            {
                int limit = pos + maxSamples;
                int floor = pos + minSamples;

                int bestSplit = limit;
                double bestEnergy = double.MaxValue;

                for (int w = limit; w >= floor; w -= windowSamples)
                {
                    int winStart = Math.Max(pos, w - windowSamples);
                    if (winStart >= w) break;

                    double energy = Rms(pcm, winStart, w);
                    if (energy < bestEnergy)
                    {
                        bestEnergy = energy;
                        bestSplit = w;
                    }
                }

                end = bestSplit;
            }

            int sliceBytes = (end - pos) * BytesPerSample;
            var slice = new byte[sliceBytes];
            Buffer.BlockCopy(pcm, pos * BytesPerSample, slice, 0, sliceBytes);

            chunks.Add(new Chunk(
                StartMs: SamplesToMilliseconds(pos),
                EndMs: SamplesToMilliseconds(end),
                Pcm: slice));

            pos = end;
        }

        return chunks;
    }

    private static double Rms(byte[] pcm, int startSample, int endSample)
    {
        double sum = 0;
        int count = 0;
        for (int i = startSample; i < endSample; i++)
        {
            short s = BitConverter.ToInt16(pcm, i * BytesPerSample);
            sum += (double)s * s;
            count++;
        }
        return count == 0 ? 0.0 : Math.Sqrt(sum / count);
    }

    internal static string EncodeToWavBase64(byte[] pcm)
    {
        const int headerSize = 44;
        int dataLen = pcm.Length;
        int byteRate = SampleRate * BytesPerSample;

        var wav = new byte[headerSize + dataLen];
        using var ms = new MemoryStream(wav, writable: true);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataLen);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(SampleRate);
        bw.Write(byteRate);
        bw.Write((short)BytesPerSample);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataLen);
        bw.Write(pcm);
        bw.Flush();

        return Convert.ToBase64String(wav);
    }

    internal static async Task<string> TranscribeChunkAsync(
        HttpClient http, string endpoint, string model, string wavBase64)
    {
        var payload = new
        {
            model,
            stream = false,
            options = new
            {
                temperature = 0.0,
                num_predict = 4096,
                repeat_penalty = 1.05,
                repeat_last_n = 64
            },
            messages = new object[]
            {
                new { role = "user", content = "", images = new[] { wavBase64 } }
            }
        };

        string json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        string url = $"{endpoint.TrimEnd('/')}/api/chat";
        using HttpResponseMessage resp = await http.PostAsync(url, content);

        string body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Ollama returned {(int)resp.StatusCode}: {body.Trim()}",
                null,
                resp.StatusCode);

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("message", out var msg) ||
            !msg.TryGetProperty("content", out var textEl))
        {
            throw new InvalidOperationException($"Unexpected Ollama response: {body}");
        }

        string text = textEl.GetString() ?? string.Empty;

        const string marker = "<asr_text>";
        int idx = text.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0) text = text[(idx + marker.Length)..];

        return text.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    internal static string FormatProgressBarLine(
        int done,
        int total,
        TimeSpan elapsed,
        int currentMs,
        int? currentChunk = null,
        string? activity = null,
        int width = 110)
    {
        double pct = total == 0 ? 1.0 : Math.Clamp((double)done / total, 0.0, 1.0);

        int terminalWidth = Math.Clamp(width, 20, 240);
        int barWidth = terminalWidth switch
        {
            >= 120 => 24,
            >= 90 => 20,
            >= 70 => 16,
            >= 55 => 12,
            _ => 8
        };
        int filled = (int)Math.Round(pct * barWidth);
        string bar = new string('#', filled) + new string('-', barWidth - filled);

        TimeSpan eta = pct > 0.0001
            ? TimeSpan.FromSeconds(Math.Max(0, elapsed.TotalSeconds / pct - elapsed.TotalSeconds))
            : TimeSpan.Zero;

        string pctStr = (pct * 100).ToString("0.0", CultureInfo.InvariantCulture);
        string chunkText = currentChunk.HasValue
            ? $"  chunk {currentChunk.Value}/{total}"
            : string.Empty;
        string etaText = $"  ETA {FormatCompactProgressTime(eta)}";
        string atText = $"  at {FormatCompactProgressTime(TimeSpan.FromMilliseconds(currentMs))}";
        string activityText = !string.IsNullOrWhiteSpace(activity)
            ? $"  Processing {activity}"
            : string.Empty;

        string line;
        if (terminalWidth >= 140)
        {
            line = $"  [{bar}] {pctStr,5}%{chunkText}{etaText}{atText}{activityText}";
        }
        else if (terminalWidth >= 110)
        {
            line = $"  [{bar}] {pctStr,5}%{chunkText}{etaText}{atText}";
        }
        else if (terminalWidth >= 90)
        {
            line = $"  [{bar}] {pctStr,5}%{chunkText}{etaText}";
        }
        else if (terminalWidth >= 70)
        {
            line = $"  [{bar}] {pctStr,5}%{chunkText}";
        }
        else if (terminalWidth >= 55)
        {
            line = $"  [{bar}] {pctStr,5}%";
        }
        else
        {
            line = $"  [{bar}]";
        }

        int fitWidth = Math.Max(1, terminalWidth - 1);
        return line.Length > fitWidth ? line[..fitWidth] : line;
    }

    private static void DrawProgressBar(
        int done,
        int total,
        TimeSpan elapsed,
        int currentMs,
        int? currentChunk = null,
        string? activity = null)
    {
        int width = GetTerminalWidth();
        string line = FormatProgressBarLine(
            done,
            total,
            elapsed,
            currentMs,
            currentChunk,
            activity,
            width);

        int clearCount = Math.Max(0, _lastProgressLen - line.Length);
        _lastProgressLen = line.Length;

        Console.Write('\r');
        Console.Write(line);
        if (clearCount > 0)
            Console.Write(new string(' ', clearCount));
        Console.Write('\r');
    }

    private static void DrawStatusLine(string status)
    {
        int width = GetTerminalWidth();
        int fitWidth = Math.Max(1, width - 1);
        string line = status.Length > fitWidth ? status[..fitWidth] : status;

        int clearCount = Math.Max(0, _lastProgressLen - line.Length);
        _lastProgressLen = line.Length;

        Console.Write('\r');
        Console.Write(line);
        if (clearCount > 0)
            Console.Write(new string(' ', clearCount));
        Console.Write('\r');
    }

    internal static string WriteSrt(string path, List<Segment> segments) =>
        WriteSrt(path, segments, null);

    internal static string WriteSrt(string path, List<Segment> segments, string? taskId)
    {
        var sb = new StringBuilder();
        int index = 1;

        foreach (Segment seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg.Text)) continue;

            sb.Append(index++.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(FormatSrtTime(seg.StartMs))
              .Append(" --> ")
              .Append(FormatSrtTime(seg.EndMs))
              .Append('\n');
            sb.Append(seg.Text).Append("\n\n");
        }

        string text = sb.ToString();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            TryAtomicWriteWithRetry(path, text, encoding, 5, 100);
            return path;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                throw;

            string fallbackPath = GetFallbackSrtPath(path, taskId);
            try
            {
                TryAtomicWriteWithRetry(fallbackPath, text, encoding, 5, 100);
                Console.WriteLine();
                Console.WriteLine($"  WARNING: source folder is not writable ({ex.Message})");
                Console.WriteLine($"  Fallback output: {fallbackPath}");
                return fallbackPath;
            }
            catch (Exception fallbackEx)
            {
                Console.WriteLine();
                Console.WriteLine($"  WARNING: SRT could not be written: {fallbackEx.Message}");
                return path;
            }
        }
    }

    private static string FormatSrtTime(int totalMs)
    {
        if (totalMs < 0) totalMs = 0;
        int h = totalMs / 3_600_000;
        totalMs %= 3_600_000;
        int m = totalMs / 60_000;
        totalMs %= 60_000;
        int s = totalMs / 1_000;
        totalMs %= 1_000;
        return string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00}:{s:00},{totalMs:000}");
    }

    private static string FormatHms(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        int h = (int)t.TotalHours;
        return string.Create(CultureInfo.InvariantCulture, $"{h:00}:{t.Minutes:00}:{t.Seconds:00}");
    }

    internal sealed record Chunk(int StartMs, int EndMs, byte[] Pcm);
    internal sealed record Segment(int StartMs, int EndMs, string Text);

    internal sealed class TaskState
    {
        public int StateVersion { get; set; }
        public string TaskId { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public string SourceFingerprint { get; set; } = string.Empty;
        public string Endpoint { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public int DurationMs { get; set; }
        public string Status { get; set; } = "in_progress";
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public List<ChunkState> Chunks { get; set; } = new();
    }

    internal sealed class ChunkState
    {
        public string Id { get; set; } = string.Empty;
        public int StartMs { get; set; }
        public int EndMs { get; set; }
        public string Status { get; set; } = "pending";
        public string Text { get; set; } = string.Empty;
        public int Attempts { get; set; }
        public string? LastError { get; set; }
        public DateTimeOffset? LastAttemptUtc { get; set; }
    }
}
