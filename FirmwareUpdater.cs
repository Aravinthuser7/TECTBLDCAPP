using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BLDC_Demo
{
    // ────────────────────────────────────────────────────────────
    //  What a card reports on its HTTP status pages
    //    GET http://<ip>/ota/status    ESP32 firmware
    //    GET http://<ip>/stm32/status  STM32 link + versions
    // ────────────────────────────────────────────────────────────
    public sealed class CardStatus
    {
        public bool Reachable;
        public string Error = string.Empty;

        public int DeviceId = -1;          // -1 = card firmware does not report it yet
        public int HwRev = -1;
        public int EspFwVersion = -1;
        public string EspVersion = string.Empty;
        public string RunningSlot = string.Empty;
        public bool Pending;
        public bool MotorsRunning;

        public bool StmLink;
        public int StmProtocol;
        public int StmFwVersion;

        public bool ReportsIdentity => DeviceId >= 0 && HwRev >= 0;
    }

    // ────────────────────────────────────────────────────────────
    //  Firmware upload over Ethernet (HTTP, port 80 on the card).
    //  Card side: ota_server.cpp / stm32_update.cpp in the ESP32 project.
    // ────────────────────────────────────────────────────────────
    public static class FirmwareUpdater
    {
        // Must match OTA_PASSWORD in the ESP32 project's include/app_config.h
        public const string OtaKey = "techtron-ota";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler { UseProxy = false };
            var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
            c.DefaultRequestHeaders.ExpectContinue = false;   // the card does not do 100-continue
            return c;
        }

        public static async Task<CardStatus> ReadStatusAsync(string ip, CancellationToken ct)
        {
            var st = new CardStatus();
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(4));
                    string ota = await GetStringAsync($"http://{ip}/ota/status", cts.Token);
                    st.EspVersion = JsonString(ota, "version");
                    st.RunningSlot = JsonString(ota, "running");
                    st.Pending = JsonBool(ota, "pending");
                    st.MotorsRunning = JsonBool(ota, "motors_running");
                    st.DeviceId = JsonInt(ota, "device_id", -1);
                    st.HwRev = JsonInt(ota, "hw_rev", -1);
                    st.EspFwVersion = JsonInt(ota, "fw_version", -1);

                    string stm = await GetStringAsync($"http://{ip}/stm32/status", cts.Token);
                    st.StmLink = JsonBool(stm, "link");
                    st.StmProtocol = JsonInt(stm, "protocol", 0);
                    st.StmFwVersion = JsonInt(stm, "fw_version", 0);
                }
                st.Reachable = true;
            }
            catch (Exception ex)
            {
                st.Error = ex is TaskCanceledException ? "no answer on port 80" : ex.Message;
            }
            return st;
        }

        private static async Task<string> GetStringAsync(string url, CancellationToken ct)
        {
            using (HttpResponseMessage r = await Http.GetAsync(url, ct))
            {
                if (r.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidOperationException("card firmware has no update support");
                r.EnsureSuccessStatusCode();
                return await r.Content.ReadAsStringAsync();
            }
        }

        // Image vs. card. null = fits. Throws nothing.
        public static string CheckCompatible(FirmwareImage img, CardStatus st)
        {
            if (!st.Reachable)
                return $"Card not reachable for firmware update ({st.Error}). " +
                       "If it runs an old firmware, flash the ESP32 once over USB.";
            if (st.ReportsIdentity && (st.DeviceId != img.DeviceId || st.HwRev != img.HwRev))
                return $"Firmware is for device {img.DeviceId} hardware V{img.HwRev}, " +
                       $"this card is device {st.DeviceId} hardware V{st.HwRev}.";
            if (st.MotorsRunning)
                return "A motor is running - stop the conveyor first.";
            if (img.Target == FirmwareTarget.Esp32 && st.Pending)
                return "The card is still confirming its last ESP32 update - wait a minute and retry.";
            if (img.Target == FirmwareTarget.Stm32 && st.StmLink && st.StmProtocol < 4)
                return $"The STM32 runs protocol v{st.StmProtocol} without bootloader - flash BLDC_V2_full.hex over SWD once.";
            return null;
        }

        // Uploads and waits for the card to come back. null = success, else the reason.
        public static async Task<string> UploadAsync(string ip, FirmwareImage img,
                                                     Action<string> log, CancellationToken ct)
        {
            bool esp = img.Target == FirmwareTarget.Esp32;
            string url = esp ? $"http://{ip}/ota" : $"http://{ip}/stm32";

            var content = new ByteArrayContent(img.Data);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            req.Headers.Add("X-OTA-Key", OtaKey);
            req.Headers.Add("X-FW-CRC32", img.Crc32.ToString("X8"));

            log($"  sending {img.Data.Length:N0} bytes, CRC-32 {img.Crc32:X8} ...");
            string body;
            HttpStatusCode code;
            try
            {
                using (HttpResponseMessage r = await Http.SendAsync(req, ct))
                {
                    code = r.StatusCode;
                    body = await r.Content.ReadAsStringAsync();
                }
            }
            catch (TaskCanceledException)
            {
                return ct.IsCancellationRequested ? "aborted" : "no answer from the card (timeout)";
            }
            catch (HttpRequestException ex)
            {
                return "connection failed: " + (ex.InnerException?.Message ?? ex.Message);
            }

            if (code != HttpStatusCode.OK)
                return $"card refused ({(int)code}): {body}";
            log("  card: " + body);

            if (!esp) return null;   // STM32: the card already waited for the new app to report in

            // ESP32 reboots into the new firmware, then confirms it ~30 s later.
            log("  waiting for the card to restart and confirm the new firmware ...");
            DateTime until = DateTime.UtcNow.AddSeconds(120);
            await Task.Delay(5000, ct);
            while (DateTime.UtcNow < until)
            {
                CardStatus st = await ReadStatusAsync(ip, ct);
                if (st.Reachable && !st.Pending)
                {
                    log($"  running {st.EspVersion} on {st.RunningSlot}" +
                        (st.EspFwVersion >= 0 ? $", firmware version {st.EspFwVersion}" : ""));
                    return null;
                }
                await Task.Delay(3000, ct);
            }
            return "card did not confirm the new firmware within 2 minutes " +
                   "(it may have rolled back to the previous one - check its status page)";
        }

        // ── tiny JSON readers (flat objects from the card) ──
        private static string JsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        private static bool JsonBool(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(true|false)");
            return m.Success && m.Groups[1].Value == "true";
        }

        private static int JsonInt(string json, string key, int dflt)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : dflt;
        }
    }
}
