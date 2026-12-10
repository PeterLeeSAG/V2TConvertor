using System.Diagnostics;
using System.Text;
using Xunit;

namespace Qwen3AsrOllama.Tests;

public sealed class AudioMergerTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), $"v2t-merge-{Guid.NewGuid():N}");

    public AudioMergerTests()
    {
        Directory.CreateDirectory(_tempDirectory);
    }

    [Fact]
    public void DiscoverFiles_PreservesExplicitOrderAndDeduplicatesFiles()
    {
        string first = Path.Combine(_tempDirectory, "first.wav");
        string second = Path.Combine(_tempDirectory, "second.mp3");
        File.WriteAllBytes(first, []);
        File.WriteAllBytes(second, []);

        IReadOnlyList<string> result =
            AudioMerger.DiscoverFiles([second, first, second], false).ToList();

        Assert.Equal(
            [Path.GetFullPath(second), Path.GetFullPath(first)],
            result);
    }

    [Fact]
    public void DiscoverFiles_SortsDirectoryContentsByName()
    {
        string subdirectory = Path.Combine(_tempDirectory, "recordings");
        Directory.CreateDirectory(subdirectory);
        string first = Path.Combine(subdirectory, "A.wav");
        string second = Path.Combine(subdirectory, "b.mp3");
        string ignored = Path.Combine(subdirectory, "notes.txt");
        File.WriteAllBytes(first, []);
        File.WriteAllBytes(second, []);
        File.WriteAllText(ignored, "ignore");

        IReadOnlyList<string> result =
            AudioMerger.DiscoverFiles([subdirectory], false).ToList();

        Assert.Equal(
            [Path.GetFullPath(first), Path.GetFullPath(second)],
            result);
    }

    [Fact]
    public async Task MergeAsync_DoesNotAllowInputAsOutput()
    {
        string input = Path.Combine(_tempDirectory, "input.wav");
        File.WriteAllBytes(input, []);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AudioMerger.MergeAsync([input], input, overwrite: false));

        Assert.Contains("cannot be one of the input files", exception.Message);
    }

    [Fact]
    public async Task MergeAsync_DoesNotOverwriteExistingOutputByDefault()
    {
        string input = Path.Combine(_tempDirectory, "input.wav");
        string output = Path.Combine(_tempDirectory, "output.wav");
        CreateSilentWav(input, 100);
        File.WriteAllBytes(output, [1, 2, 3]);

        IOException exception = await Assert.ThrowsAsync<IOException>(
            () => AudioMerger.MergeAsync([input], output, overwrite: false));

        Assert.Contains("Use --overwrite", exception.Message);
    }

    [Fact]
    public async Task MergeAsync_M4aOutputDoesNotExceedLowestSourceBitRate()
    {
        if (!FfmpegIsAvailable())
            return;

        string first = Path.Combine(_tempDirectory, "first-128k.m4a");
        string second = Path.Combine(_tempDirectory, "second-96k.m4a");
        string output = Path.Combine(_tempDirectory, "combined.m4a");
        CreateToneM4a(first, 128, 1);
        CreateToneM4a(second, 96, 1);

        await AudioMerger.MergeAsync(
            [first, second],
            output,
            overwrite: false);

        int firstBitRate = GetAudioBitRate(first);
        int secondBitRate = GetAudioBitRate(second);
        int outputBitRate = GetAudioBitRate(output);

        Assert.True(firstBitRate > 0);
        Assert.True(secondBitRate > 0);
        Assert.True(outputBitRate > 0);
        Assert.True(
            outputBitRate <= Math.Min(firstBitRate, secondBitRate),
            $"Merged bitrate {outputBitRate} bps exceeded source minimum " +
            $"{Math.Min(firstBitRate, secondBitRate)} bps.");
    }

    [Fact]
    public async Task MergeAsync_MergesTwoWavFiles()
    {
        if (!FfmpegIsAvailable())
            return;

        string first = Path.Combine(_tempDirectory, "first.wav");
        string second = Path.Combine(_tempDirectory, "second.wav");
        string output = Path.Combine(_tempDirectory, "combined.wav");
        CreateSilentWav(first, 100);
        CreateSilentWav(second, 150);

        AudioMerger.MergeProgress? finalProgress = null;
        AudioMerger.MergeResult result =
            await AudioMerger.MergeAsync(
                [first, second],
                output,
                overwrite: false,
                progress =>
                {
                    finalProgress = progress;
                });

        Assert.True(result.OutputBytes > 44);
        Assert.True(File.Exists(output));
        Assert.NotNull(finalProgress);
        Assert.Equal(1, finalProgress.Fraction);
        Assert.NotEqual(TimeSpan.Zero, finalProgress.Elapsed);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private static bool FfmpegIsAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                ArgumentList = { "-version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return false;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void CreateToneM4a(
        string path,
        int bitRateKbps,
        int durationSeconds)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("lavfi");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(
            $"sine=frequency=440:duration={durationSeconds}");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add($"{bitRateKbps}k");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add(path);

        using var process = Process.Start(psi);
        Assert.NotNull(process);
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0,
            $"ffmpeg failed while creating {Path.GetFileName(path)}.");
    }

    private static int GetAudioBitRate(string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffprobe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("a:0");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("stream=bit_rate");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(path);

        using var process = Process.Start(psi);
        Assert.NotNull(process);
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0);
        string firstLine = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;
        return int.TryParse(firstLine, out int bitRate) ? bitRate : 0;
    }

    private static void CreateSilentWav(string path, int durationMs)
    {
        const int sampleRate = 48000;
        const short channels = 1;
        const short bytesPerSample = 2;
        int dataLength = sampleRate * channels * bytesPerSample * durationMs / 1000;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bytesPerSample);
        writer.Write((short)(channels * bytesPerSample));
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
        writer.Flush();
    }
}
