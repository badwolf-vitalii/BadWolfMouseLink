using System.Drawing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace BadWolfMouseLink;

internal sealed class MainForm : Form
{
    private readonly TextBox _key = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly TextBox _remoteIp = new() { Dock = DockStyle.Fill, PlaceholderText = "192.168.1.25" };
    private readonly TextBox _bindIp = new() { Dock = DockStyle.Fill, Text = "0.0.0.0" };
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Value = Protocol.Port, Width = 125 };
    private readonly Button _generate = new() { Text = "Generate", AutoSize = true };
    private readonly Button _copy = new() { Text = "Copy", AutoSize = true };
    private readonly CheckBox _showKey = new() { Text = "Show", AutoSize = true };
    private readonly Button _switch = new() { Text = "Switch to remote", AutoSize = true };
    private readonly Button _listen = new() { Text = "Start receiver", AutoSize = true };
    private readonly Button _refreshIps = new() { Text = "Refresh IPs", AutoSize = true };
    private readonly Label _senderStatus = new() { AutoSize = false, Dock = DockStyle.Fill };
    private readonly Label _receiverStatus = new() { AutoSize = false, Dock = DockStyle.Fill };
    private readonly TextBox _localIps = new() { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _senderTab = new("Sender (mouse connected here)");
    private readonly TabPage _receiverTab = new("Receiver (controlled PC)");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly MouseCapture _capture;
    private volatile SenderSession? _sender;
    private ReceiverSession? _receiver;
    private bool _closing;

    public MainForm()
    {
        Text = "BadWolfMouseLink 0.1.2";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(700, 410);
        MinimumSize = new Size(640, 420);
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(14) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(new Label { Text = "BadWolf Mouse Link", Font = new Font(Font.FontFamily, 19, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 0, 0, 10) });
        var settings = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 10) };
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        settings.Controls.Add(FieldLabel("Pairing key"), 0, 0);
        var keyRow = new TableLayoutPanel { ColumnCount = 4, Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0) };
        keyRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; ++i) keyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        keyRow.Controls.Add(_key, 0, 0); keyRow.Controls.Add(_generate, 1, 0); keyRow.Controls.Add(_copy, 2, 0); keyRow.Controls.Add(_showKey, 3, 0);
        settings.Controls.Add(keyRow, 1, 0);
        settings.Controls.Add(FieldLabel("UDP port"), 0, 1); settings.Controls.Add(_port, 1, 1);
        root.Controls.Add(settings);
        BuildSender(); BuildReceiver();
        _tabs.TabPages.Add(_senderTab); _tabs.TabPages.Add(_receiverTab);
        root.Controls.Add(_tabs);
        root.Controls.Add(new Label { Text = "Ctrl+Alt+F10 switches control. The keyboard stays local. Closing the app stops forwarding.", AutoSize = true, Margin = new Padding(0, 10, 0, 0) });
        Controls.Add(root);

        _generate.Click += (_, _) => _key.Text = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _copy.Click += (_, _) => { if (_key.TextLength > 0) { try { Clipboard.SetText(_key.Text); } catch (Exception ex) { ShowError(ex.Message); } } };
        _showKey.CheckedChanged += (_, _) => _key.UseSystemPasswordChar = !_showKey.Checked;
        _switch.Click += (_, _) => ToggleSender();
        _listen.Click += (_, _) => ToggleReceiver();
        _refreshIps.Click += (_, _) => RefreshIps();
        _tabs.SelectedIndexChanged += (_, _) => UpdateStatus();
        _capture = new MouseCapture(() => _sender?.IsForwarding == true, sample => _sender?.Enqueue(sample), Hotkey, reason => _sender?.Stop(reason));
        RefreshIps();
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();
    }

    private void BuildSender()
    {
        var panel = TabLayout();
        panel.RowCount = 4;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.Controls.Add(FieldLabel("Receiver IPv4"), 0, 0); panel.Controls.Add(_remoteIp, 1, 0);
        panel.Controls.Add(_switch, 1, 1);
        var note = new Label { Text = "Start the receiver first. Release all mouse buttons before switching. You can minimize this window.", AutoSize = true, MaximumSize = new Size(530, 0) };
        panel.Controls.Add(note, 0, 2); panel.SetColumnSpan(note, 2);
        panel.Controls.Add(_senderStatus, 0, 3); panel.SetColumnSpan(_senderStatus, 2);
        _senderTab.Controls.Add(panel);
    }

    private void BuildReceiver()
    {
        var panel = TabLayout();
        panel.RowCount = 4;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        panel.Controls.Add(FieldLabel("Bind IPv4"), 0, 0); panel.Controls.Add(_bindIp, 1, 0);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0) };
        buttons.Controls.Add(_listen); buttons.Controls.Add(_refreshIps); panel.Controls.Add(buttons, 1, 1);
        panel.Controls.Add(FieldLabel("Local IPv4s"), 0, 2); panel.Controls.Add(_localIps, 1, 2);
        panel.Controls.Add(_receiverStatus, 0, 3); panel.SetColumnSpan(_receiverStatus, 2);
        _receiverTab.Controls.Add(panel);
    }

    private static TableLayoutPanel TabLayout()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(12) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return panel;
    }
    private static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 5, 4, 5) };

    private void Hotkey()
    {
        // Emergency unlock happens on the capture thread, even if the UI is busy.
        var current = _sender;
        if (current?.Running == true) { current.Stop(); return; }
        if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() =>
        {
            if (!_closing && _tabs.SelectedTab == _senderTab) ToggleSender();
        }));
    }

    private void ToggleSender()
    {
        if (_sender?.Running == true) { _sender.Stop(); UpdateStatus(); return; }
        if (_sender is { Finished: false }) return;
        if (_receiver is { Finished: false }) { ShowError("Stop the receiver on this PC first."); return; }
        if (!_capture.Ready) { ShowError(_capture.Error ?? "Mouse capture is not ready."); return; }
        if (!IPAddress.TryParse(_remoteIp.Text.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast) || LocalAddresses().Contains(ip))
        { ShowError("Enter the IPv4 address of the other PC, not this computer."); return; }
        if (!TryKey(out var key)) return;
        _sender = new SenderSession(ip, (int)_port.Value, key);
        _sender.Start(); UpdateStatus();
    }

    private void ToggleReceiver()
    {
        if (_receiver?.Running == true) { _receiver.Stop(); UpdateStatus(); return; }
        if (_receiver is { Finished: false }) return;
        if (_sender is { Finished: false }) { ShowError("Return to local control before starting the receiver."); return; }
        if (!IPAddress.TryParse(_bindIp.Text.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            (!ip.Equals(IPAddress.Any) && !LocalAddresses().Contains(ip)))
        { ShowError("Enter a local IPv4 address or 0.0.0.0."); return; }
        if (string.IsNullOrWhiteSpace(_key.Text)) _key.Text = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        if (!TryKey(out var key)) return;
        _receiver = new ReceiverSession(ip, (int)_port.Value, key);
        _receiver.Start(); UpdateStatus();
    }

    private bool TryKey(out byte[] key)
    {
        try
        {
            key = Convert.FromBase64String(_key.Text.Trim());
            if (key.Length == 32) return true;
        }
        catch (FormatException) { }
        key = [];
        ShowError("Use a 32-byte Base64 pairing key. Generate it on the receiver and copy it to the sender.");
        return false;
    }

    private void UpdateStatus()
    {
        if (_closing || _capture is null) return;
        var sender = _sender;
        bool senderBusy = sender is { Finished: false }, receiverBusy = _receiver is { Finished: false };
        bool remote = sender?.IsForwarding == true;
        _switch.Text = sender?.Running == true ? "Return to local" : "Switch to remote";
        _switch.Enabled = !receiverBusy && _capture.Ready && (!senderBusy || sender?.Running == true);
        _listen.Text = _receiver?.Running == true ? "Stop receiver" : "Start receiver";
        _listen.Enabled = !senderBusy && (!receiverBusy || _receiver?.Running == true);
        _key.ReadOnly = senderBusy || receiverBusy; _generate.Enabled = !senderBusy && !receiverBusy;
        _port.Enabled = !senderBusy && !receiverBusy; _remoteIp.ReadOnly = senderBusy; _bindIp.ReadOnly = receiverBusy;
        string controlState = remote ? "REMOTE CONTROL" : sender?.Running == true ? "LOCAL CONTROL (CONNECTING / PAUSED)" : "LOCAL CONTROL";
        _senderStatus.Text = $"{controlState}\r\n" +
            (_capture.Error is not null ? _capture.Error : sender?.Status ?? "Ready. Use the hotkey or Switch to remote.") +
            (remote ? $"\r\nMeasured application RTT (last): {sender!.Rtt}\r\nInput callback to UDP send (last): {sender.InputToSend}" : "");
        _senderStatus.ForeColor = remote ? Color.DarkGreen : SystemColors.ControlText;
        _receiverStatus.Text = _receiver is null ? "Receiver stopped." : !_receiver.Running ?
            (_receiver.Status.StartsWith("Receiver error:") ? _receiver.Status : "Receiver stopped.") : _receiver.Status;
        Text = remote ? "BadWolfMouseLink — REMOTE" : sender?.Running == true ? "BadWolfMouseLink — WAITING" : "BadWolfMouseLink 0.1.2";
    }

    private static IEnumerable<IPAddress> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Distinct();
    private void RefreshIps()
    {
        try { _localIps.Text = string.Join(Environment.NewLine, LocalAddresses()); }
        catch (Exception ex) { _localIps.Text = ex.Message; }
    }
    private void ShowError(string text) => MessageBox.Show(this, text, "BadWolfMouseLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true; _timer.Stop();
        _sender?.Stop(); _receiver?.Stop(); _capture.Dispose();
        _sender?.Join(); _receiver?.Join(); _timer.Dispose();
        base.OnFormClosing(e);
    }
}
