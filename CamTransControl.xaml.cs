using BLDC_Demo.Controls;
using BLDC_Demo.Models;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace BLDC_Demo
{
    /// <summary>
    /// CAM / TRANS station settings + live status. Registers: see cam_trans.h in the firmware.
    /// Settings shown are the CARD's values (echo in the telemetry); a box the user changed is
    /// never overwritten until SET CONFIGURATION was pressed (then 2 s hold, same idea as the
    /// MDR panels).
    /// </summary>
    public partial class CamTransControl : UserControl
    {
        public BL BLLogic { get; set; }

        private static readonly string[] InputNames = { "Input 1 (SL1D)", "Input 2 (SR1D)", "Input 3 (SL2D)", "Input 4 (SR2D)" };
        private static readonly string[] StateNames = { "OFF", "NOT HOMED - waiting for HOME pulse", "HOMING (cam down)",
                                                        "HOME  \u2714", "CAM UP", "TRANS running", "CAM DOWN (back home)", "FAULT" };
        private static readonly string[] FaultNames = { "none", "cam did not reach HOME (prox down)", "cam did not reach prox UP" };

        private DispatcherTimer _timer;
        private bool _syncing;
        private bool _dirty;
        private DateTime _hold = DateTime.MinValue;

        public CamTransControl()
        {
            InitializeComponent();
            foreach (ComboBox cb in new[] { BoxInCombo, HomeInCombo, UpInCombo, DownInCombo })
                foreach (string n in InputNames) cb.Items.Add(new ComboBoxItem { Content = n });
            BoxInCombo.SelectedIndex = 0; HomeInCombo.SelectedIndex = 1;
            UpInCombo.SelectedIndex = 2; DownInCombo.SelectedIndex = 3;

            // any user change marks the settings "dirty" (programmatic changes are filtered by _syncing)
            foreach (ComboBox cb in new[] { CamModeCombo, CamMdrCombo, TransDirCombo, BoxInCombo, HomeInCombo, UpInCombo, DownInCombo })
                cb.SelectionChanged += (s, e) => { if (!_syncing) _dirty = true; };
            foreach (TextBox tb in new[] { TransMsBox, CamTimeoutBox })
                tb.TextChanged += (s, e) => { if (!_syncing) _dirty = true; };
            foreach (CheckBox ck in new[] { ActHigh0, ActHigh1, ActHigh2, ActHigh3 })
                ck.Click += (s, e) => _dirty = true;

            Loaded += (s, e) =>
            {
                Refresh();
                if (_timer == null)
                {
                    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                    _timer.Tick += (a, b) => Refresh();
                }
                _timer.Start();
            };
            Unloaded += (s, e) => { _timer?.Stop(); _dirty = false; };
        }

        private BL ActiveBL => BLLogic ?? (Application.Current.MainWindow as MainWindow)?.BLLogic;
        private bool Connected => ActiveBL != null && ActiveBL.IsConnected;

        private void CamEditToggle_Click(object sender, RoutedEventArgs e)
        {
            bool on = CamEditToggle.IsChecked == true;
            if (!on)
            {
                System.Windows.Input.Keyboard.ClearFocus();
                _dirty = false;                       // back to showing the card's values
                _hold = DateTime.MinValue;
            }
            CamFieldsGrid.IsEnabled = on;
        }

        // ───────────────────────── send ─────────────────────────
        private void CamSet_Click(object sender, RoutedEventArgs e)
        {
            if (!Connected) return;
            if (!int.TryParse(TransMsBox.Text.Trim(), out int transMs) || transMs < 50 || transMs > 60000)
            { MessageBox.Show("TRANS RUN TIME must be 50 - 60000 ms.", "Cam / Trans", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!int.TryParse(CamTimeoutBox.Text.Trim(), out int timeout) || timeout < 500 || timeout > 30000)
            { MessageBox.Show("CAM TRAVEL TIMEOUT must be 500 - 30000 ms.", "Cam / Trans", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            int mask = (ActHigh0.IsChecked == true ? 1 : 0) | (ActHigh1.IsChecked == true ? 2 : 0) |
                       (ActHigh2.IsChecked == true ? 4 : 0) | (ActHigh3.IsChecked == true ? 8 : 0);
            BL bl = ActiveBL;

            // settings first, the mode (enable) LAST so it never starts with half-sent settings
            bl.SendWriteCommand(0x01A1, (ushort)(CamMdrCombo.SelectedIndex == 1 ? 1 : 0));
            bl.SendWriteCommand(0x01A2, (ushort)(TransDirCombo.SelectedIndex == 1 ? 1 : 0));
            bl.SendWriteCommand(0x01A3, (ushort)transMs);
            bl.SendWriteCommand(0x01A4, (ushort)timeout);
            bl.SendWriteCommand(0x01A5, (ushort)Math.Max(0, BoxInCombo.SelectedIndex));
            bl.SendWriteCommand(0x01A6, (ushort)Math.Max(0, HomeInCombo.SelectedIndex));
            bl.SendWriteCommand(0x01A7, (ushort)Math.Max(0, UpInCombo.SelectedIndex));
            bl.SendWriteCommand(0x01A8, (ushort)Math.Max(0, DownInCombo.SelectedIndex));
            bl.SendWriteCommand(0x01A9, (ushort)mask);
            bl.SendWriteCommand(0x01A0, (ushort)(CamModeCombo.SelectedIndex == 1 ? 1 : 0));

            _dirty = false;
            _hold = DateTime.UtcNow.AddSeconds(2);    // keep showing what was just set until the card confirms
        }

        private void CamTestHome_Click(object sender, RoutedEventArgs e)
        { if (Connected) ActiveBL.SendWriteCommand(0x01AA, 1); }

        private void CamTestBox_Click(object sender, RoutedEventArgs e)
        { if (Connected) ActiveBL.SendWriteCommand(0x01AB, 1); }

        // ───────────────────────── show the card's values ─────────────────────────
        private void Refresh()
        {
            bool connected = Connected;
            CamSetButton.IsEnabled = CamTestHomeButton.IsEnabled = CamTestBoxButton.IsEnabled = connected;
            ModbusDevice d = connected ? ActiveBL.CurrentDevice : null;
            if (d == null) return;

            ShowStatus(d);
            if (!_dirty && DateTime.UtcNow >= _hold) ShowSettings(d);
        }

        private void ShowSettings(ModbusDevice d)
        {
            _syncing = true;
            try
            {
                if (d.CamEnable == 0 || d.CamEnable == 1) CamModeCombo.SelectedIndex = d.CamEnable;
                if (d.CamIsRight == 0 || d.CamIsRight == 1) CamMdrCombo.SelectedIndex = d.CamIsRight;
                if (d.CamTransRev == 0 || d.CamTransRev == 1) TransDirCombo.SelectedIndex = d.CamTransRev;
                if (d.CamTransMs >= 0 && !TransMsBox.IsKeyboardFocusWithin) TransMsBox.Text = d.CamTransMs.ToString();
                if (d.CamTimeoutMs >= 0 && !CamTimeoutBox.IsKeyboardFocusWithin) CamTimeoutBox.Text = d.CamTimeoutMs.ToString();
                if (d.CamInBox >= 0 && d.CamInBox < 4) BoxInCombo.SelectedIndex = d.CamInBox;
                if (d.CamInHome >= 0 && d.CamInHome < 4) HomeInCombo.SelectedIndex = d.CamInHome;
                if (d.CamInUp >= 0 && d.CamInUp < 4) UpInCombo.SelectedIndex = d.CamInUp;
                if (d.CamInDown >= 0 && d.CamInDown < 4) DownInCombo.SelectedIndex = d.CamInDown;
                if (d.CamActiveMask >= 0)
                {
                    ActHigh0.IsChecked = (d.CamActiveMask & 1) != 0; ActHigh1.IsChecked = (d.CamActiveMask & 2) != 0;
                    ActHigh2.IsChecked = (d.CamActiveMask & 4) != 0; ActHigh3.IsChecked = (d.CamActiveMask & 8) != 0;
                }
            }
            finally { _syncing = false; }
        }

        private void ShowStatus(ModbusDevice d)
        {
            if (d.CamState >= 0) CamStateText.Text = d.CamState < StateNames.Length ? StateNames[d.CamState] : d.CamState.ToString();
            if (d.CamFault >= 0) CamFaultText.Text = d.CamFault < FaultNames.Length ? FaultNames[d.CamFault] : "code " + d.CamFault;
            if (d.CamCycles >= 0) CamCyclesText.Text = d.CamCycles.ToString();
            CamStateText.Foreground = d.CamState == 7 ? Brushes.Firebrick : (d.CamState == 3 ? Brushes.SeaGreen : Brushes.Black);

            Ellipse[] dots = { InDot0, InDot1, InDot2, InDot3 };
            TextBlock[] txt = { InText0, InText1, InText2, InText3 };
            for (int i = 0; i < 4; i++)
            {
                bool on = d.CamInputs >= 0 && (d.CamInputs & (1 << i)) != 0;
                dots[i].Fill = on ? new SolidColorBrush(Color.FromRgb(0x00, 0xC8, 0x53)) : new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB));
                string role = i == d.CamInBox ? "  \u2192 BOX" : i == d.CamInHome ? "  \u2192 HOME" :
                              i == d.CamInUp ? "  \u2192 PROX UP" : i == d.CamInDown ? "  \u2192 PROX DOWN" : "";
                txt[i].Text = InputNames[i] + role;
            }
        }
    }
}