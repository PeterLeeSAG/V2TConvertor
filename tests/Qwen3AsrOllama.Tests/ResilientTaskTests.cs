using System.Net;
using System.Text;
using System.Text.Json;

namespace Qwen3AsrOllama.Tests;

public sealed class ResilientTaskTests
{
    [Fact]
    public void HistoricalTaskPathsMatchCaseInsensitively()
    {
        string oldPath = @"C:\Users\PETERLEE\Documents\Audio Recording\Unisoft course\Lesson1.m4a";
        string currentPath = @"C:\Users\PETERLEE\Documents\Audio Recording\Unisoft course\lesson1.m4a";

        Assert.Equal(
            Program.NormalizePath(oldPath),
            Program.NormalizePath(currentPath));
    }

    [Fact]
    public void FallbackPathsAreInsidePerUserLocalAppData()
    {
        const string taskId = "94a568d6b1fb";
        string sourcePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Audio Recording",
            "lesson1.m4a");

        string statePath = Program.GetFallbackTaskStatePath(sourcePath, taskId);
        string srtPath = Program.GetFallbackSrtPath(sourcePath, taskId);

        Assert.Contains("V2TConvertor", statePath);
        Assert.Contains(taskId, statePath);
        Assert.Equal(".srt", Path.GetExtension(srtPath));
        Assert.Contains(taskId, srtPath);
    }

    [Fact]
    public void LargeSampleTimelineConversionsDoNotOverflow()
    {
        const int largeSampleCount = 143_352_746;

        int milliseconds = Program.SamplesToMilliseconds(largeSampleCount);

        Assert.True(milliseconds > 8_000_000);
        Assert.True(Program.MillisecondsToSamples(milliseconds) > 143_000_000);
    }

    [Fact]
    public void ThreeMinuteTimelineHasOrderedNonNegativeChunks()
    {
        const int sampleRate = 16_000;
        var pcm = new byte[180 * sampleRate * 2];

        List<Program.Chunk> chunks = Program.BuildTimelineChunks(pcm);

        Assert.NotEmpty(chunks);
        Assert.True(chunks[0].StartMs >= 0);
        foreach (Program.Chunk chunk in chunks)
        {
            Assert.True(chunk.StartMs >= 0);
            Assert.True(chunk.EndMs >= chunk.StartMs);
        }
        Assert.Equal(180_000, chunks[^1].EndMs);
    }

    [Fact]
    public void ProgressBarLineIncludesCurrentAndTotalChunkNumbers()
    {
        string line = Program.FormatProgressBarLine(
            done: 230,
            total: 239,
            elapsed: TimeSpan.FromSeconds(61),
            currentMs: 7_170_000,
            currentChunk: 230,
            activity: "c0270",
            width: 140);

        Assert.Contains("chunk 230/239", line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\n', line);
        Assert.True(line.Length < 140);
    }

    [Fact]
    public async Task TranscriptionRetriesTransientOllamaFailure()
    {
        var handler = new StubHttpMessageHandler();
        using var http = new HttpClient(handler);

        string text = await Program.TranscribeChunkWithRetryAsync(
            http,
            "http://localhost:11434",
            "frozenlab/qwen3-asr:1.7b",
            "abc",
            maxAttempts: 3,
            TimeSpan.Zero);

        Assert.Equal("Hello from the retry.", text);
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task TranscriptionStopsAfterConfiguredAttempts()
    {
        var handler = new StubHttpMessageHandler(alwaysFail: true);
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.TranscribeChunkWithRetryAsync(
                http,
                "http://localhost:11434",
                "frozenlab/qwen3-asr:1.7b",
                "abc",
                maxAttempts: 2,
                TimeSpan.Zero));

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task RepeatLimitStopsBeforeUsingRemainingAttempts()
    {
        var handler = new RepeatLimitHttpMessageHandler();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.TranscribeChunkWithRetryAsync(
                http,
                "http://localhost:11434",
                "frozenlab/qwen3-asr:1.7b",
                "abc",
                maxAttempts: 3,
                TimeSpan.Zero));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task TimeoutStopsBeforeUsingRemainingAttempts()
    {
        var handler = new TimeoutHttpMessageHandler();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.TranscribeChunkWithRetryAsync(
                http,
                "http://localhost:11434",
                "frozenlab/qwen3-asr:1.7b",
                "abc",
                maxAttempts: 3,
                TimeSpan.Zero));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void SavedTaskStateSkipsCompletedChunksAndKeepsPartialText()
    {
        string statePath = Path.Combine(
            Path.GetTempPath(),
            $"qwen3-asr-state-{Guid.NewGuid():N}.json");
        string srtPath = Path.ChangeExtension(statePath, ".srt");

        try
        {
            var state = new Program.TaskState
            {
                StateVersion = 1,
                TaskId = "test-task",
                SourcePath = "test.wav",
                SourceFingerprint = "test-fingerprint",
                Endpoint = "http://localhost:11434",
                Model = "frozenlab/qwen3-asr:1.7b",
                DurationMs = 20_000,
                Status = "partial",
                Chunks =
                {
                    new Program.ChunkState
                    {
                        Id = "chunk-1",
                        StartMs = 0,
                        EndMs = 10_000,
                        Status = "done",
                        Text = "completed text",
                        Attempts = 1
                    },
                    new Program.ChunkState
                    {
                        Id = "chunk-2",
                        StartMs = 10_000,
                        EndMs = 20_000,
                        Status = "failed",
                        Attempts = 3,
                        LastError = "temporary failure"
                    }
                }
            };

            Program.SaveTaskState(statePath, state);
            Program.TaskState resumed = Program.LoadTaskState(statePath);
            List<Program.Segment> segments = Program.GetDoneSegments(resumed);
            Program.WriteSrt(srtPath, segments);

            Assert.Equal("test-task", resumed.TaskId);
            Assert.Single(segments);
            Assert.Equal("completed text", segments[0].Text);
            Assert.Equal("failed", resumed.Chunks[1].Status);
            Assert.True(File.Exists(srtPath));
            Assert.Contains("completed text", File.ReadAllText(srtPath));
        }
        finally
        {
            if (File.Exists(statePath)) File.Delete(statePath);
            if (File.Exists(srtPath)) File.Delete(srtPath);
        }
    }

    private sealed class RepeatLimitHttpMessageHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(
                    "{\"error\":\"prediction aborted, token repeat limit reached\"}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class TimeoutHttpMessageHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            throw new TaskCanceledException("The request was canceled because the HTTP timeout elapsed.");
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly bool _alwaysFail;
        public int RequestCount { get; private set; }

        public StubHttpMessageHandler(bool alwaysFail = false)
        {
            _alwaysFail = alwaysFail;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;

            if (_alwaysFail)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"temporarily unavailable\"}", Encoding.UTF8, "application/json")
                });
            }

            if (RequestCount < 3)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"temporarily unavailable\"}", Encoding.UTF8, "application/json")
                });
            }

            string body = JsonSerializer.Serialize(new
            {
                message = new
                {
                    content = "English<asr_text>Hello from the retry."
                }
            });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
