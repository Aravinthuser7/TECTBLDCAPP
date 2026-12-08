using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace BLDC_Demo
{
    // ────────────────────────────────────────────────────────────
    //  Firmware upgrade over Ethernet for one or more cards.
    //  Opened from Network Services -> "Upgrade FW" with the selected
    //  (or all discovered) modules.
    //
    //  Before anything is sent:
    //   1. the file must contain a firmware identity block (FirmwareImage)
    //   2. its CRC-32 is computed and sent along; the card recomputes it
    //   3. device id + hardware revision must match the card's
    //  The card repeats checks 2 and 3 itself before it switches over.
    // ────────────────────────────────────────────────────────────
    public partial class FirmwareUploadControl : UserControl
    {
        private FirmwareImage _image;
        private CancellationTokenSource _cts;

        public FirmwareUploadControl()
        {
            InitializeComponent();
        }

        // Devices to offer (called by the window that hosts this control)
        public void SetDevices(IEnumerable<NetworkModule> modules)
        {
            LstDevices.Items.Clear();
            foreach (NetworkModule m in modules) LstDevices.Items.Add(m);
            if (LstDevices.Items.Count > 0) LstDevices.SelectAll();
        }

        public bool IsUploading => _cts != null;

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select Firmware .BIN File",
                Filter = "BIN Files (*.bin)|*.bin|All Files (*.*)|*.*",
                FilterIndex = 1
            };
            if (dialog.ShowDialog() != true) return;

            TxtFirmwarePath.Text = dialog.FileName;
            _image = null;
            try
            {
                FirmwareImage img = FirmwareImage.Load(dialog.FileName);
                AppendOutput("── Firmware file ──");
                AppendOutput(img.Describe());
                string problem = img.Validate();
                if (problem != null)
                {
                    AppendOutput("ERROR: " + problem);
                    return;
                }
                _image = img;
                AppendOutput("File OK.");
            }
            catch (Exception ex)
            {
                AppendOutput("ERROR: cannot read the file: " + ex.Message);
            }
        }

        private async void BtnUploadOne_Click(object sender, RoutedEventArgs e)
        {
            List<NetworkModule> targets = LstDevices.SelectedItems.Cast<NetworkModule>().ToList();
            if (targets.Count == 0)
            {
                AppendOutput("ERROR: Please select a device to upload to.");
                return;
            }
            await RunUploadAsync(targets);
        }

        private async void BtnUploadAll_Click(object sender, RoutedEventArgs e)
        {
            List<NetworkModule> targets = LstDevices.Items.Cast<NetworkModule>().ToList();
            if (targets.Count == 0)
            {
                AppendOutput("ERROR: No devices available to upload to.");
                return;
            }
            await RunUploadAsync(targets);
        }

        private void BtnAbortUploading_Click(object sender, RoutedEventArgs e)
        {
            if (_cts == null) return;
            AppendOutput("Abort requested - stopping after the current step. " +
                         "A card that was mid-upload keeps its old firmware.");
            _cts.Cancel();
        }

        private async Task RunUploadAsync(List<NetworkModule> targets)
        {
            if (_image == null)
            {
                AppendOutput("ERROR: Please select a valid firmware .BIN file first.");
                return;
            }

            FirmwareImage img = _image;
            string what = img.Target == FirmwareTarget.Esp32
                ? "The cards restart (PLC / app connection drops for ~10 s)."
                : "The motor controllers restart; motors must be stopped.";
            MessageBoxResult ok = MessageBox.Show(
                $"Upload {img.TargetText} firmware version {img.FwVersion}\n" +
                $"({img.FileName}, CRC-32 {img.Crc32:X8})\n" +
                $"to {targets.Count} card(s)?\n\n{what}\nDo NOT power off during the upgrade.",
                "Confirm Firmware Upgrade", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ok != MessageBoxResult.Yes) return;

            _cts = new CancellationTokenSource();
            SetUploadingState(true);
            int done = 0, failed = 0, skipped = 0;

            try
            {
                foreach (NetworkModule m in targets)
                {
                    if (_cts.IsCancellationRequested) { skipped++; continue; }
                    AppendOutput($"── {m.IpAddress}  {m.StationName} ──");

                    CardStatus st = await FirmwareUpdater.ReadStatusAsync(m.IpAddress, _cts.Token);
                    if (st.Reachable)
                    {
                        AppendOutput($"  card: device {Show(st.DeviceId)}, hardware V{Show(st.HwRev)}, " +
                                     $"ESP32 {st.EspVersion} (v{Show(st.EspFwVersion)}), " +
                                     $"STM32 {(st.StmLink ? "link up" : "link DOWN")} v{st.StmFwVersion} protocol {st.StmProtocol}");
                    }

                    string problem = FirmwareUpdater.CheckCompatible(img, st);
                    if (problem == null && st.Reachable && !st.ReportsIdentity)
                    {
                        // Card firmware from before identity checks: cannot verify the hardware.
                        MessageBoxResult go = MessageBox.Show(
                            $"{m.IpAddress} runs an older firmware that does not report its hardware " +
                            $"revision, so the app cannot check that this file fits.\n\n" +
                            $"Upload anyway (file is for device {img.DeviceId}, hardware V{img.HwRev})?",
                            "Hardware not verified", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                        if (go != MessageBoxResult.Yes) problem = "skipped (hardware not verified)";
                    }
                    if (problem != null)
                    {
                        AppendOutput("  NOT UPDATED: " + problem);
                        failed++;
                        continue;
                    }

                    string err = await FirmwareUpdater.UploadAsync(m.IpAddress, img, AppendOutputSafe, _cts.Token);
                    if (err == null)
                    {
                        AppendOutput("  OK");
                        if (img.Target == FirmwareTarget.Esp32)
                            m.FirmwareRev = $"ESP32 v{img.FwVersion}";
                        done++;
                    }
                    else
                    {
                        AppendOutput("  FAILED: " + err);
                        failed++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                AppendOutput("Aborted.");
            }
            finally
            {
                AppendOutput($"══ Done: {done} updated, {failed} failed/refused" +
                             (skipped > 0 ? $", {skipped} skipped (aborted)" : "") + " ══");
                _cts.Dispose();
                _cts = null;
                SetUploadingState(false);
            }
        }

        private static string Show(int v) => v < 0 ? "?" : v.ToString();

        private void SetUploadingState(bool isUploading)
        {
            BtnUploadOne.IsEnabled = !isUploading;
            BtnUploadAll.IsEnabled = !isUploading;
            BtnBrowse.IsEnabled = !isUploading;
            BtnAbortUploading.IsEnabled = isUploading;
        }

        private void AppendOutputSafe(string message) =>
            Dispatcher.Invoke(() => AppendOutput(message));

        private void AppendOutput(string message)
        {
            TxtOutput.AppendText(message + "\n");
            TxtOutput.ScrollToEnd();
        }
    }
}
