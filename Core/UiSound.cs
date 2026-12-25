using System;
using System.IO;
using System.Media;

namespace ExpertNormCAD.Core
{
    /// <summary>
    /// Короткий приятный сигнал завершения задачи. Звук генерируется программно
    /// (две ноты с плавным затуханием), внешние файлы не нужны.
    /// </summary>
    public static class UiSound
    {
        private static readonly object Sync = new();
        private static SoundPlayer? _player;
        private static MemoryStream? _stream;
        private static SoundPlayer? _errorPlayer;
        private static MemoryStream? _errorStream;

        /// <summary>Можно отключить (по умолчанию включено).</summary>
        public static bool Enabled { get; set; } = true;

        public static void PlayDone()
        {
            if (!Enabled) return;

            try
            {
                lock (Sync)
                {
                    if (_player == null)
                    {
                        _stream = BuildChimeStream();
                        _player = new SoundPlayer(_stream);
                        _player.Load();
                    }
                    _player.Play();
                }
            }
            catch
            {
                // звук не критичен для работы
            }
        }

        /// <summary>Ненавязчивый сигнал о новой версии или контрольной сборке.</summary>
        public static void PlayNotice() => PlayDone();

        /// <summary>Мягкий низкий двухимпульсный сигнал ошибки.</summary>
        public static void PlayError()
        {
            if (!Enabled) return;
            try
            {
                lock (Sync)
                {
                    if (_errorPlayer == null)
                    {
                        _errorStream = BuildErrorStream();
                        _errorPlayer = new SoundPlayer(_errorStream);
                        _errorPlayer.Load();
                    }
                    _errorPlayer.Play();
                }
            }
            catch { }
        }

        private static MemoryStream BuildErrorStream()
        {
            const int sampleRate = 22050;
            const double duration = 0.42;
            int samples = (int)(sampleRate * duration);
            var data = new short[samples];
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / sampleRate;
                bool active = (t >= 0.02 && t < 0.15) || (t >= 0.23 && t < 0.36);
                if (!active) continue;
                double local = t < 0.15 ? t - 0.02 : t - 0.23;
                double envelope = Math.Min(1.0, local / 0.012) * Math.Exp(-5.0 * local / 0.13);
                data[i] = (short)(Math.Sin(2 * Math.PI * 440.0 * local) * envelope * short.MaxValue * 0.16);
            }
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                int bytes = data.Length * 2;
                w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + bytes);
                w.Write(new[] { 'W', 'A', 'V', 'E' });
                w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(sampleRate);
                w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
                w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(bytes);
                foreach (short sample in data) w.Write(sample);
            }
            ms.Position = 0;
            return ms;
        }

        /// <summary>Две ноты: соль первой октавы → до второй, с плавным затуханием.</summary>
        private static MemoryStream BuildChimeStream()
        {
            const int sampleRate = 22050;
            const double totalSeconds = 0.55;
            int samples = (int)(sampleRate * totalSeconds);

            var notes = new (double Freq, double Start, double Dur, double Vol)[]
            {
                (784.0, 0.00, 0.22, 0.30),   // G5
                (1046.5, 0.16, 0.34, 0.26)   // C6
            };

            var data = new short[samples];
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / sampleRate;
                double value = 0.0;

                foreach (var n in notes)
                {
                    if (t < n.Start || t > n.Start + n.Dur) continue;

                    double local = t - n.Start;
                    double attack = Math.Min(1.0, local / 0.012);
                    double decay = Math.Exp(-3.2 * local / n.Dur);
                    double env = attack * decay;

                    value += n.Vol * env * (Math.Sin(2 * Math.PI * n.Freq * local)
                                          + 0.22 * Math.Sin(2 * Math.PI * n.Freq * 2 * local));
                }

                value = Math.Clamp(value, -1.0, 1.0);
                data[i] = (short)(value * short.MaxValue * 0.9);
            }

            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                int dataBytes = data.Length * 2;

                w.Write(new[] { 'R', 'I', 'F', 'F' });
                w.Write(36 + dataBytes);
                w.Write(new[] { 'W', 'A', 'V', 'E' });

                w.Write(new[] { 'f', 'm', 't', ' ' });
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(sampleRate);
                w.Write(sampleRate * 2);
                w.Write((short)2);
                w.Write((short)16);

                w.Write(new[] { 'd', 'a', 't', 'a' });
                w.Write(dataBytes);
                foreach (short s in data) w.Write(s);
            }

            ms.Position = 0;
            return ms;
        }
    }
}
