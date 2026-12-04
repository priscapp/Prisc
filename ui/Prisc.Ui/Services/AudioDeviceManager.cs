using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Prisc.Interop;

namespace Prisc.UI
{
    /// <summary>An enumerated audio endpoint. DeviceId is what prisc_recorder consumes verbatim
    /// (Windows: WASAPI MMDevice endpoint id; macOS: CoreAudio device UID; or "default").</summary>
    public sealed record AudioDeviceInfo(string DeviceId, string DeviceType, string FriendlyName);

    /// <summary>
    /// Cross-platform audio device enumeration (mirrors the WPF Prisc.Video.AudioDeviceManager
    /// API). Windows uses NAudio.Wasapi (MMDevice ids match what the recorder's wasapi sources
    /// expect); macOS asks the CoreAudio HAL through <see cref="CaptureDevices"/> (prisc_interop;
    /// device UIDs, matching the coreaudio sources).
    /// </summary>
    public static class AudioDeviceManager
    {
        public const string TypeSpeaker = "speaker";
        public const string TypeMicrophone = "microphone";
        public const string DefaultDeviceId = "default";

        /// <summary>Output/render devices; the "default" pseudo-device is always first.</summary>
        public static List<AudioDeviceInfo> GetSpeakers() => GetDevices(TypeSpeaker);

        /// <summary>Input/capture devices; the "default" pseudo-device is always first.</summary>
        public static List<AudioDeviceInfo> GetMicrophones() => GetDevices(TypeMicrophone);

        /// <summary>Returns the id when it still exists, else "default" (WPF semantics).</summary>
        public static string VerifySpeakerOrDefault(string deviceId) => Verify(deviceId, GetSpeakers());

        /// <summary>Returns the id when it still exists, else "default" (WPF semantics).</summary>
        public static string VerifyMicrophoneOrDefault(string deviceId) => Verify(deviceId, GetMicrophones());

        private static string Verify(string deviceId, List<AudioDeviceInfo> devices)
        {
            return !String.IsNullOrEmpty(deviceId) && devices.Any(d => d.DeviceId == deviceId)
                ? deviceId
                : DefaultDeviceId;
        }

        private static List<AudioDeviceInfo> GetDevices(string type)
        {
            var list = new List<AudioDeviceInfo>();
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var flow = type == TypeSpeaker ? DataFlow.Render : DataFlow.Capture;
                    using var enumerator = new MMDeviceEnumerator();

                    var defName = "Default device";
                    try
                    {
                        using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
                        defName = "Default - " + def.FriendlyName;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("No default audio endpoint for " + type + ": " + ex.Message);
                        // a machine with no microphone (or no speaker) has no default one, which
                        // Windows reports as ERROR_NOT_FOUND: the plain "Default device" row is right
                        // there, so nothing failed (CLOWD-A/26/3K — ~1,000 events of nothing)
                        if (ex.HResult != ERROR_NOT_FOUND)
                            ReportOnce(ex, "audio.default-endpoint");
                    }

                    list.Add(new AudioDeviceInfo(DefaultDeviceId, type, defName));

                    // by index, each device on its own: one that vanishes mid-enumeration or whose
                    // driver keeps a broken property store must cost that device, not every device
                    // listed after it (CLOWD-2Z)
                    var devices = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
                    var count = devices.Count;
                    for (var i = 0; i < count; i++)
                    {
                        try
                        {
                            using var device = devices[i];
                            list.Add(new AudioDeviceInfo(device.ID, type, device.FriendlyName));
                        }
                        catch (Exception ex) when (IsDeviceEnvironmentFailure(ex))
                        {
                            Debug.WriteLine($"Skipped audio device {i} ({type}): {ex.Message}");
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Skipped audio device {i} ({type}): {ex}");
                            ReportOnce(ex, "audio.enumerate-device");
                        }
                    }

                    return list;
                }

                list.Add(new AudioDeviceInfo(DefaultDeviceId, type, "Default device"));

                if (OperatingSystem.IsMacOS())
                    list.AddRange(GetCoreAudioDevices(type));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to enumerate audio devices (" + type + "): " + ex.Message);
                ReportOnce(ex, "audio.enumerate");
                if (list.Count == 0)
                    list.Add(new AudioDeviceInfo(DefaultDeviceId, type, "Default device"));
            }

            return list;
        }

        /// <summary>The macOS HAL list for <paramref name="type"/>. Empty on any failure (logged): the
        /// caller always has the "default" pseudo-device first.</summary>
        private static IEnumerable<AudioDeviceInfo> GetCoreAudioDevices(string type)
        {
            var kind = type == TypeSpeaker ? DeviceKind.AudioOutput : DeviceKind.AudioInput;
            var devices = CaptureDevices.TryEnumerate(kind, out var error);
            if (devices == null)
            {
                Debug.WriteLine("CoreAudio enumeration failed: " + error?.Message);
                ReportOnce(error, "audio.coreaudio-enumerate");
                return Array.Empty<AudioDeviceInfo>();
            }

            return devices.Select(device => new AudioDeviceInfo(device.Id, type, device.Name)).ToList();
        }

        /// <summary><c>HRESULT_FROM_WIN32(ERROR_NOT_FOUND)</c>, carried by both the runtime's
        /// COMException and NAudio 3's CoreAudioException. Matched by code: the message is the
        /// OS's, localized ("要素が見つかりません。", "Элемент не найден."), and on some machines it
        /// is a stale COM error description from another call altogether ("oldValue has incorrect
        /// type for this property", grouped under CLOWD-A by its identical stack).</summary>
        private const int ERROR_NOT_FOUND = unchecked((int)0x80070490);

        /// <summary>
        /// A failure reading one device that belongs to the machine, not to Prisc: a COM error
        /// (the device was removed between the listing and the read — SPAPI_E_NO_SUCH_DEVINST
        /// 0xE000020B, AUDCLNT_E_DEVICE_INVALIDATED — or its driver's property store is broken),
        /// or a property of a type its key does not allow, which NAudio's cast rejects. Nothing to
        /// report: the device is skipped and the rest are listed.
        /// </summary>
        private static bool IsDeviceEnvironmentFailure(Exception ex) => ex is COMException or InvalidCastException;

        // (operation, exception type, HRESULT) already reported by this process
        private static readonly ConcurrentDictionary<string, byte> _reported = new();

        /// <summary>
        /// Reports a failure the first time this process sees it. The lists are enumerated on
        /// demand, but on every ask — each recording-strip tile asks whether its source has a
        /// device, each device menu lists them — so a fault that persists on one machine would
        /// otherwise be reported hundreds of times (392 events from 11 users).
        /// </summary>
        private static void ReportOnce(Exception ex, string operation)
        {
            if (ex == null)
                return;

            var key = operation + "|" + ex.GetType().FullName + "|" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture);
            if (_reported.TryAdd(key, 0))
                SentryConfig.CaptureHandled(ex, operation);
        }
    }
}
