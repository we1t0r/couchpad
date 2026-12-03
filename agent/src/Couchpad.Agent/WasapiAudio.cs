using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Couchpad.Agent.Core;

namespace Couchpad.Agent;

/// <summary>
/// Звук из колонок ПК через WASAPI loopback: Windows отдаёт то, что идёт на устройство вывода по умолчанию,
/// без драйверов и разрешений. Приводим к 48 кГц стерео float.
/// <para>
/// «Заглушить колонки» — громкость устройства в ноль. Не Mute: на части звуковых карт выключенный звук
/// приходит и в запись тишиной, а громкость на запись не влияет. Прежняя громкость записана в файл — если
/// агент упадёт, она вернётся при следующем запуске (<see cref="RestoreAfterCrash"/>).
/// </para>
/// </summary>
sealed class WasapiAudio(string dataDir) : IAudioSource
{
    readonly object gate = new();
    readonly Dictionary<string, int> mutedDevices = new();

    string SavedFile => Path.Combine(dataDir, "speakers-volume.txt");

    public IDisposable Start(bool muteSpeakers, Action<float[], int> samples)
    {
        var stop = new CancellationTokenSource();
        var worker = Task.Run(() => FollowDefaultOutput(muteSpeakers, samples, stop.Token));
        return new Stop(() =>
        {
            stop.Cancel();
            try
            {
                worker.GetAwaiter().GetResult();
            }
            finally
            {
                stop.Dispose();
            }
        });
    }

    async Task FollowDefaultOutput(bool muteSpeakers, Action<float[], int> samples, CancellationToken stop)
    {
#pragma warning disable CS0618
        WasapiLoopbackCapture? capture = null;
#pragma warning restore CS0618
        MMDevice? device = null;
        string? deviceId = null;
        bool muted = false;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            do
            {
                try
                {
                    using var devices = new MMDeviceEnumerator();
                    devices.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var current);
                    try
                    {
                        var currentId = current?.ID;
                        if (capture?.CaptureState == CaptureState.Capturing && currentId == deviceId)
                            continue;

                        CloseCapture();
                        if (current is null)
                            continue;

                        capture = CreateCapture(current, samples);
                        device = current;
                        deviceId = currentId;
                        current = null;
                        muted = ApplyVolume(device, deviceId!, muteSpeakers);
                    }
                    finally
                    {
                        current?.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    // При отключении устройства WASAPI может вернуть ошибку до появления нового выхода.
                    Debug.WriteLine(ex);
                }
            } while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            CloseCapture();
        }

        void CloseCapture()
        {
            if (device is null)
                return;
            try
            {
                capture?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            finally
            {
                if (muted)
                    Unmute(device, deviceId!);
                muted = false;
                device.Dispose();
                device = null;
                deviceId = null;
                capture = null;
            }
        }
    }

    static
#pragma warning disable CS0618
    WasapiLoopbackCapture CreateCapture(MMDevice device, Action<float[], int> samples)
    {
        // Устаревший, но простой и проверенный способ записать всё, что играет; новый WasapiRecorder пока не нужен.
        var capture = new WasapiLoopbackCapture(device);
#pragma warning restore CS0618
        try
        {
            var converter = new Converter(capture.WaveFormat);
            capture.DataAvailable += (_, e) =>
            {
                var (buffer, count) = converter.Convert(e.Buffer, e.BytesRecorded);
                if (count > 0)
                    samples(buffer, count);
            };
            capture.StartRecording();
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    string VolumeFile(string deviceId) =>
        Path.Combine(dataDir, $"speakers-volume-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId)))}.txt");

    bool ApplyVolume(MMDevice device, string id, bool muteSpeakers)
    {
        lock (gate)
        {
            try
            {
                if (mutedDevices.TryGetValue(id, out var count))
                {
                    if (muteSpeakers)
                        mutedDevices[id] = count + 1;
                    return muteSpeakers;
                }
                var path = VolumeFile(id);
                RestoreVolume(path, device);
                if (!muteSpeakers)
                    return false;
                var volume = device.AudioEndpointVolume.MasterVolumeLevelScalar;
                File.WriteAllText(path, id + "\n" + volume.ToString(CultureInfo.InvariantCulture));
                device.AudioEndpointVolume.MasterVolumeLevelScalar = 0;
                mutedDevices[id] = 1;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return false;
            }
        }
    }

    void Unmute(MMDevice device, string id)
    {
        lock (gate)
        {
            try
            {
                if (!mutedDevices.TryGetValue(id, out var count))
                    return;
                if (count > 1)
                {
                    mutedDevices[id] = count - 1;
                    return;
                }
                mutedDevices.Remove(id);
                RestoreVolume(VolumeFile(id), device);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        }
    }

    /// <summary>Агент упал, пока колонки были заглушены, — вернуть им громкость.</summary>
    public void RestoreAfterCrash()
    {
        RestoreVolume(SavedFile);
        if (!Directory.Exists(dataDir))
            return;
        foreach (var path in Directory.EnumerateFiles(dataDir, "speakers-volume-*.txt"))
            RestoreVolume(path);
    }

    static void RestoreVolume(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            var id = File.ReadLines(path).FirstOrDefault();
            if (string.IsNullOrEmpty(id))
                return;
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDevice(id);
            RestoreVolume(path, device);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    static void RestoreVolume(string path, MMDevice device)
    {
        if (!File.Exists(path))
            return;
        var lines = File.ReadAllLines(path);
        // Если пользователь поднял громкость на ПК, сохраняем его выбор.
        if (lines.Length >= 2 && float.TryParse(lines[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var volume)
            && device.AudioEndpointVolume.MasterVolumeLevelScalar < 0.005f)
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume;
        File.Delete(path);
    }

    sealed class Stop(Action action) : IDisposable
    {
        int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
                action();
        }
    }

    /// <summary>Из формата устройства (обычно float, 44,1 или 48 кГц, 2–8 каналов) — в 48 кГц стерео float.</summary>
    sealed class Converter(WaveFormat format)
    {
        readonly int channels = format.Channels;
        readonly double step = (double)format.SampleRate / IAudioSource.Rate;
        // Общий формат WASAPI с 32 битами — на деле всегда float, даже если записан как «extensible».
        readonly bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        readonly int bytes = format.BitsPerSample / 8;
        float[] output = new float[4096];
        double position; // дробная позиция в исходных кадрах для передискретизации

        public (float[] Buffer, int Count) Convert(byte[] data, int length)
        {
            var frames = length / (bytes * channels);
            var outFrames = (int)((frames - position) / step) + 2;
            if (output.Length < outFrames * 2)
                output = new float[outFrames * 2];
            var count = 0;
            while (position < frames)
            {
                var i = (int)position;
                var frac = (float)(position - i);
                var (l0, r0) = Frame(data, i);
                var (l1, r1) = i + 1 < frames ? Frame(data, i + 1) : (l0, r0);
                output[count++] = l0 + (l1 - l0) * frac;
                output[count++] = r0 + (r1 - r0) * frac;
                position += step;
            }
            position -= frames;
            return (output, count);
        }

        (float L, float R) Frame(byte[] data, int frame)
        {
            var offset = frame * bytes * channels;
            var l = Sample(data, offset);
            // Моно — в оба уха; 5.1 и больше — берём передние левый и правый.
            var r = channels > 1 ? Sample(data, offset + bytes) : l;
            return (l, r);
        }

        float Sample(byte[] data, int offset) => (isFloat, bytes) switch
        {
            (true, 4) => BitConverter.ToSingle(data, offset),
            (false, 2) => BitConverter.ToInt16(data, offset) / 32768f,
            (false, 3) => ((data[offset] << 8 | data[offset + 1] << 16 | data[offset + 2] << 24) >> 8) / 8388608f,
            (false, 4) => BitConverter.ToInt32(data, offset) / 2147483648f,
            _ => 0,
        };
    }
}
