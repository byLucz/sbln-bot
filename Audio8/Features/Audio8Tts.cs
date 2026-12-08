using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Net.Http.Headers;

namespace sblngavnav6.Audio8
{
    internal readonly record struct Audio8VoteAudio(string Path, TimeSpan AnnounceDuration, TimeSpan CountdownDuration);

    internal sealed class Audio8TtsComposer
    {
        private const int SampleRate = 44100;
        private const int Channels = 2;
        private const int CountdownSeconds = 10;
        private const float BackgroundGain = 0.4f;
        private const int MinTtsBytes = 1000;
        private const int MaxTtsBytes = 2 * 1024 * 1024;

        private static readonly WaveFormat TargetFormat = new(SampleRate, 16, Channels);
        private static readonly TimeSpan StaleAudioLifetime = TimeSpan.FromHours(2);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly Lazy<float[]> CachedBackground = new(LoadBackground);

        public async Task<Audio8VoteAudio> BuildAsync(
            IReadOnlyList<string> items,
            string winner,
            HttpClient http,
            CancellationToken cancellationToken = default)
        {
            var audioDir = ResolveAudioDirectory();
            Directory.CreateDirectory(audioDir);
            CleanupStale(audioDir);

            var path = Path.Combine(audioDir, $"vote_{Guid.NewGuid():N}.wav");
            var background = new BackgroundLoop(CachedBackground.Value);
            var announceDuration = TimeSpan.Zero;

            try
            {
                await using (var writer = new WaveFileWriter(path, TargetFormat))
                {
                    announceDuration += await SpeakAsync(writer, "Такие варики").ConfigureAwait(false);

                    for (var i = 0; i < items.Count; i++)
                        announceDuration += await SpeakAsync(writer, $"Вариант {i + 1}. {items[i]}").ConfigureAwait(false);

                    announceDuration += await SpeakAsync(writer, "Голосование началось").ConfigureAwait(false);

                    WritePcm(background.Take(CountdownSeconds * SampleRate * Channels), writer);

                    var winnerSamples = await FetchTtsSamplesAsync(http, $"Я выбираааю: {winner}", cancellationToken).ConfigureAwait(false);
                    WritePcm(winnerSamples, writer);
                }

                return new Audio8VoteAudio(path, announceDuration, TimeSpan.FromSeconds(CountdownSeconds));
            }
            catch
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }

            async Task<TimeSpan> SpeakAsync(WaveFileWriter writer, string text)
            {
                var samples = await FetchTtsSamplesAsync(http, text, cancellationToken).ConfigureAwait(false);
                WritePcm(background.Mix(samples, BackgroundGain), writer);
                return TimeSpan.FromSeconds((double)samples.Length / Channels / SampleRate);
            }
        }

        private static string ResolveAudioDirectory() =>
            Environment.GetEnvironmentVariable("SBLN_AUDIO_DIR") ?? Path.Combine(AppContext.BaseDirectory, "audio");

        private static void CleanupStale(string audioDir)
        {
            foreach (var file in Directory.GetFiles(audioDir, "vote_*.wav"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - StaleAudioLifetime)
                        File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private static float[] LoadBackground()
        {
            var path = FindCountdown(Path.Combine(AppContext.BaseDirectory, "audio"));
            if (path is null)
                return [];

            using var stream = File.OpenRead(path);
            return DecodeMp3(stream);
        }

        private static string FindCountdown(string audioDir)
        {
            var direct = Path.Combine(audioDir, "countdown.mp3");
            if (File.Exists(direct))
                return direct;

            var directory = Directory.GetParent(audioDir);
            while (directory != null)
            {
                foreach (var folder in new[] { "audio", "Audio" })
                {
                    var candidate = Path.Combine(directory.FullName, folder, "countdown.mp3");
                    if (File.Exists(candidate))
                        return candidate;
                }

                directory = directory.Parent;
            }

            return null;
        }

        private static async Task<float[]> FetchTtsSamplesAsync(HttpClient http, string text, CancellationToken cancellationToken)
        {
            var url = "https://api.flowery.pw/v1/tts" +
                      "?voice=Aleksandr&translate=false&silence=0&audio_format=mp3&playback_rate=100" +
                      $"&text={Uri.EscapeDataString(text)}";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(ProductInfoHeaderValue.Parse("sbln-bot/6.0"));

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                throw new HttpRequestException($"FloweryTTS {(int)response.StatusCode}: {body}");
            }

            if (response.Content.Headers.ContentLength > MaxTtsBytes)
                throw new InvalidDataException($"TTS слишком большой ответ ({response.Content.Headers.ContentLength} байт)");

            await using var responseStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var mp3Stream = new MemoryStream();
            var chunk = new byte[8192];
            int totalRead = 0, readNow;
            while ((readNow = await responseStream.ReadAsync(chunk, timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                totalRead += readNow;
                if (totalRead > MaxTtsBytes)
                    throw new InvalidDataException($"TTS превысил лимит {MaxTtsBytes} байт");
                mp3Stream.Write(chunk, 0, readNow);
            }

            if (mp3Stream.Length < MinTtsBytes)
                throw new InvalidDataException($"TTS слишком мало байт ({mp3Stream.Length})");

            mp3Stream.Position = 0;
            return DecodeMp3(mp3Stream);
        }

        private sealed class MpegSampleProvider(NLayer.MpegFile mpeg) : ISampleProvider
        {
            private readonly float[] _scratch = new float[4096];

            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(mpeg.SampleRate, mpeg.Channels);

            public int Read(Span<float> buffer)
            {
                var take = Math.Min(buffer.Length, _scratch.Length);
                var read = mpeg.ReadSamples(_scratch, 0, take);
                if (read > 0)
                    _scratch.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
        }

        private static float[] DecodeMp3(Stream mp3)
        {
            using var mpeg = new NLayer.MpegFile(mp3);
            var sourceRate = mpeg.SampleRate;
            var sourceChannels = mpeg.Channels;

            ISampleProvider provider = new MpegSampleProvider(mpeg);

            if (sourceRate != SampleRate)
                provider = new WdlResamplingSampleProvider(provider, SampleRate);

            if (sourceChannels == 1)
                provider = new MonoToStereoSampleProvider(provider);

            var decoded = ReadAll(provider);
            if (sourceChannels <= 2)
                return decoded;

            var frames = decoded.Length / sourceChannels;
            var stereo = new float[frames * Channels];
            for (var f = 0; f < frames; f++)
            {
                stereo[f * 2] = decoded[f * sourceChannels];
                stereo[f * 2 + 1] = decoded[f * sourceChannels + 1];
            }
            return stereo;
        }

        private static float[] ReadAll(ISampleProvider provider)
        {
            var samples = new List<float>();
            var buffer = new float[4096];

            int read;
            while ((read = provider.Read(buffer)) > 0)
                samples.AddRange(buffer.AsSpan(0, read));

            return samples.ToArray();
        }

        private static void WritePcm(float[] samples, WaveFileWriter writer)
        {
            var pcm = new byte[samples.Length * 2];

            for (var i = 0; i < samples.Length; i++)
            {
                var value = (short)Math.Clamp((int)(samples[i] * short.MaxValue), short.MinValue, short.MaxValue);
                pcm[i * 2] = (byte)value;
                pcm[i * 2 + 1] = (byte)(value >> 8);
            }

            writer.Write(pcm, 0, pcm.Length);
        }

        private sealed class BackgroundLoop
        {
            private readonly float[] _samples;
            private int _offset;

            public BackgroundLoop(float[] samples) => _samples = samples ?? [];

            public float[] Mix(float[] samples, float gain)
            {
                if (_samples.Length == 0)
                    return samples;

                var mixed = new float[samples.Length];
                for (var i = 0; i < samples.Length; i++)
                    mixed[i] = Math.Clamp(samples[i] + _samples[(_offset + i) % _samples.Length] * gain, -1f, 1f);

                Advance(samples.Length);
                return mixed;
            }

            public float[] Take(int length)
            {
                var slice = new float[length];

                if (_samples.Length > 0)
                {
                    for (var i = 0; i < length; i++)
                        slice[i] = _samples[(_offset + i) % _samples.Length];

                    Advance(length);
                }

                return slice;
            }

            private void Advance(int count)
            {
                if (_samples.Length > 0)
                    _offset = (_offset + count) % _samples.Length;
            }
        }
    }
}
