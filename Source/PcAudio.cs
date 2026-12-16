using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    internal static bool Japanese = true;
    internal static string Text(string korean, string japanese)
    {
        return Japanese ? japanese : korean;
    }

    [STAThread]
    private static void Main()
    {
        bool created;
        using (var instance = new Mutex(true, @"Local\PcAudioReceiver", out created))
        {
            if (!created)
            {
                MessageBox.Show("PC Audio가 이미 실행 중입니다.", "PC Audio");
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                object language = Application.UserAppDataRegistry.GetValue("Language");
                Japanese = language == null || Convert.ToString(language) != "ko";
            }
            catch (IOException) { }
            Application.Run(new ReceiverWindow());
        }
    }
}

internal sealed class ReceiverWindow : Form
{
    private readonly TabControl receivers = new TabControl();
    private readonly Button add = new Button();
    private readonly Button remove = new Button();
    private readonly ComboBox language = new ComboBox();
    private int nextReceiver = 1;

    public ReceiverWindow()
    {
        Text = "PC Audio";
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(555, 425);
        MinimumSize = new Size(520, 440);

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);

        var toolbar = new FlowLayoutPanel {
            AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10)
        };
        add.Text = Program.Text("수신기 추가", "受信機を追加");
        add.AutoSize = true;
        add.MinimumSize = new Size(112, 30);
        add.Margin = new Padding(0, 0, 8, 0);
        add.Click += delegate { AddReceiver(); };
        toolbar.Controls.Add(add);
        remove.Text = Program.Text("선택한 수신기 제거", "選択した受信機を削除");
        remove.AutoSize = true;
        remove.MinimumSize = new Size(130, 30);
        remove.Margin = Padding.Empty;
        remove.Enabled = false;
        remove.Click += delegate { RemoveReceiver(); };
        toolbar.Controls.Add(remove);
        language.DropDownStyle = ComboBoxStyle.DropDownList;
        language.Items.AddRange(new object[] { "日本語", "한국어" });
        language.SelectedIndex = Program.Japanese ? 0 : 1;
        language.SelectedIndexChanged += delegate {
            Program.Japanese = language.SelectedIndex == 0;
            try { Application.UserAppDataRegistry.SetValue("Language", Program.Japanese ? "ja" : "ko"); }
            catch (IOException) { }
            ApplyLanguage();
        };
        toolbar.Controls.Add(language);
        layout.Controls.Add(toolbar, 0, 0);

        receivers.Dock = DockStyle.Fill;
        receivers.AccessibleName = "AirPlay 수신기";
        receivers.Margin = Padding.Empty;
        layout.Controls.Add(receivers, 0, 1);
        Shown += delegate { AddReceiver(); };
    }

    private void AddReceiver()
    {
        var panel = new ReceiverPanel(this, nextReceiver++);
        var tab = new TabPage(panel.ReceiverName) { Tag = panel, BackColor = SystemColors.Control };
        tab.Controls.Add(panel);
        receivers.TabPages.Add(tab);
        receivers.SelectedTab = tab;
        remove.Enabled = true;
        panel.StartReceiver();
    }

    private void ApplyLanguage()
    {
        add.Text = Program.Text("수신기 추가", "受信機を追加");
        remove.Text = Program.Text("선택한 수신기 제거", "選択した受信機を削除");
        receivers.AccessibleName = Program.Text("AirPlay 수신기", "AirPlay 受信機");
        foreach (TabPage tab in receivers.TabPages) ((ReceiverPanel)tab.Tag).ApplyLanguage();
    }

    private void RemoveReceiver()
    {
        TabPage tab = receivers.SelectedTab;
        if (tab == null) return;
        ((ReceiverPanel)tab.Tag).BeginShutdown();
        receivers.TabPages.Remove(tab);
        tab.Dispose();
        remove.Enabled = receivers.TabCount != 0;
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        base.OnFormClosing(args);
        if (args.Cancel) return;
        foreach (TabPage tab in receivers.TabPages)
            ((ReceiverPanel)tab.Tag).BeginShutdown();
    }
}

internal sealed class ReceiverPanel : UserControl
{
    private const int DefaultVolume = 75;
    private const int MirrorMode = 1;
    private string NoVideoFormat { get { return Program.Text("영상 수신  ·  —", "映像受信  ·  —"); } }
    private static readonly string[] QualityArguments = { "", " -h265 -s 2560x1440", " -h265 -s 3840x2160" };
    private readonly Control dispatcher;
    private readonly int receiverNumber;
    private readonly string deviceId;
    private readonly Label status = new Label();
    private readonly Label format = new Label();
    private readonly Label videoFormat = new Label();
    private readonly Label modeLabel = new Label();
    private readonly Label qualityLabel = new Label();
    private readonly Label volumeLabel = new Label();
    private readonly Label directions = new Label();
    private bool updatingLanguage;
    private readonly TrackBar volume = new TrackBar();
    private readonly ComboBox mode = new ComboBox();
    private readonly ComboBox quality = new ComboBox();
    private readonly Button toggle = new Button();
    private readonly Button details = new Button();
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private readonly Queue<string> recentOutput = new Queue<string>();
    private Process receiver;
    private DateTime deadline;
    private bool ready;
    private bool stopping;
    private bool restartForSettings;
    private bool videoConnected;
    private bool audioConnected;
    private bool videoPinned;
    private int sentVolume;
    private bool awaitingVolume;
    private string failure;

    internal string ReceiverName { get; private set; }

    internal ReceiverPanel(Control dispatcher, int receiverNumber)
    {
        this.dispatcher = dispatcher;
        this.receiverNumber = receiverNumber;
        ReceiverName = "PC Audio " + receiverNumber;
        deviceId = CreateDeviceId(receiverNumber);
        Dock = DockStyle.Fill;
        AutoScroll = true;

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 8, Padding = new Padding(20, 18, 20, 15)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var modeRow = new FlowLayoutPanel {
            AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 12)
        };
        modeLabel.Text = Program.Text("수신 모드", "受信モード");
        modeLabel.AutoSize = true;
        modeLabel.Anchor = AnchorStyles.Left;
        modeLabel.Margin = new Padding(0, 0, 10, 0);
        modeRow.Controls.Add(modeLabel);
        mode.AccessibleName = "수신 모드";
        mode.DropDownStyle = ComboBoxStyle.DropDownList;
        mode.Margin = Padding.Empty;
        mode.Width = 145;
        mode.Items.AddRange(new object[] { Program.Text("오디오", "音声"), Program.Text("화면 미러링", "画面ミラーリング") });
        mode.SelectedIndex = MirrorMode;
        modeRow.Controls.Add(mode);
        qualityLabel = new Label {
            Text = Program.Text("화질 요청", "画質"), AutoSize = true, Anchor = AnchorStyles.Left,
            Margin = new Padding(22, 0, 8, 0)
        };
        quality.AccessibleName = "요청 영상 화질";
        quality.DropDownStyle = ComboBoxStyle.DropDownList;
        quality.Margin = Padding.Empty;
        quality.Width = 90;
        quality.Items.AddRange(new object[] { "1080p", "1440p", "4K" });
        quality.SelectedIndex = 0;
        quality.SelectedIndexChanged += delegate { RestartReceiverForSettings(); };
        modeRow.Controls.Add(qualityLabel);
        modeRow.Controls.Add(quality);
        layout.Controls.Add(modeRow, 0, 0);

        string mirrorDirections = Program.Text("같은 공유기에 연결하세요.\n아이폰·아이패드의 제어 센터에서 화면 미러링을 열고\n", "パソコンと同じ Wi-Fi に接続してください。\niPhone・iPad のコントロールセンターで「画面ミラーリング」を開き、\n") + ReceiverName + Program.Text(" 항목을 선택하세요.", "を選んでください。");
        directions = new Label {
            Text = mirrorDirections,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 16)
        };
        mode.SelectedIndexChanged += delegate {
            bool mirror = mode.SelectedIndex == MirrorMode;
            directions.Text = mirror
                ? mirrorDirections
                : Program.Text("같은 공유기에 연결하세요.\n아이폰·아이패드의 제어 센터에서 AirPlay 오디오 출력으로\n", "パソコンと同じ Wi-Fi に接続してください。\niPhone・iPad のコントロールセンターで AirPlay の音声出力を開き、\n") + ReceiverName + Program.Text(" 항목을 선택하세요.", "を選んでください。");
            qualityLabel.Visible = mirror;
            quality.Visible = mirror;
            videoFormat.Visible = mirror;
            format.Margin = new Padding(0, 0, 0, mirror ? 6 : 15);
            if (!updatingLanguage) RestartReceiverForSettings();
        };
        layout.Controls.Add(directions, 0, 1);

        status.AccessibleName = "수신기 상태";
        status.AutoSize = true;
        status.Margin = new Padding(0, 0, 0, 6);
        layout.Controls.Add(status, 0, 2);

        format.AccessibleName = "수신 형식";
        format.AutoSize = true;
        format.Margin = new Padding(0, 0, 0, 6);
        layout.Controls.Add(format, 0, 3);

        videoFormat.AccessibleName = "실제 수신 영상 해상도 및 코덱";
        videoFormat.AutoSize = true;
        videoFormat.Margin = new Padding(0, 0, 0, 15);
        layout.Controls.Add(videoFormat, 0, 4);

        volumeLabel = new Label {
            Text = Program.Text("음량  ·  ", "音量  ·  ") + DefaultVolume + "%",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2)
        };
        layout.Controls.Add(volumeLabel, 0, 5);
        volume.AccessibleName = "음량 (%)";
        volume.Maximum = 100;
        volume.Value = DefaultVolume;
        volume.SmallChange = 1;
        volume.LargeChange = 5;
        volume.TickStyle = TickStyle.None;
        volume.Width = 310;
        volume.Margin = new Padding(0, 0, 0, 7);
        volume.ValueChanged += delegate {
            volumeLabel.Text = Program.Text("음량  ·  ", "音量  ·  ") + volume.Value + "%";
        };
        layout.Controls.Add(volume, 0, 6);

        var buttons = new FlowLayoutPanel {
            AutoSize = true, WrapContents = false, Margin = Padding.Empty
        };
        toggle.AutoSize = true;
        toggle.MinimumSize = new Size(112, 30);
        toggle.Margin = new Padding(0, 0, 8, 0);
        toggle.Click += delegate {
            if (receiver == null) StartReceiver();
            else StopReceiver();
        };
        buttons.Controls.Add(toggle);
        details.Text = "오류 상세";
        details.AutoSize = true;
        details.MinimumSize = new Size(92, 30);
        details.Margin = Padding.Empty;
        details.Visible = false;
        details.Click += delegate {
            var message = new StringBuilder(failure);
            foreach (string line in recentOutput) message.AppendLine().Append(line);
            MessageBox.Show(this, message.ToString(), ReceiverName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        buttons.Controls.Add(details);
        layout.Controls.Add(buttons, 0, 7);

        timer.Interval = 250;
        timer.Tick += CheckReceiver;
        SetStoppedStatus();
    }

    private static string CreateDeviceId(int number)
    {
        // UxPlay exposes the ID as a local unicast MAC address. Derive one stable ID per slot.
        using (SHA256 sha = SHA256.Create())
        {
            byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(Environment.MachineName + "/PC Audio/" + number));
            digest[0] = (byte)((digest[0] & 0xfc) | 2);
            return BitConverter.ToString(digest, 0, 6).Replace('-', ':');
        }
    }

    internal void ApplyLanguage()
    {
        updatingLanguage = true;
        int selected = Math.Max(0, mode.SelectedIndex);
        mode.Items.Clear();
        mode.Items.AddRange(new object[] { Program.Text("오디오", "音声"), Program.Text("화면 미러링", "画面ミラーリング") });
        mode.SelectedIndex = selected;
        updatingLanguage = false;
        modeLabel.Text = Program.Text("수신 모드", "受信モード");
        qualityLabel.Text = Program.Text("화질 요청", "画質");
        volumeLabel.Text = Program.Text("음량  ·  ", "音量  ·  ") + volume.Value + "%";
        volume.AccessibleName = Program.Text("음량 (%)", "音量 (%)");
        details.Text = Program.Text("오류 상세", "エラーの詳細");
        UpdateDirections();
        SetStoppedStatus();
        ShowConnectionStatus();
    }

    private void UpdateDirections()
    {
        string intro = mode.SelectedIndex == MirrorMode
            ? Program.Text("같은 공유기에 연결하세요.\n아이폰·아이패드의 제어 센터에서 화면 미러링을 열고\n", "パソコンと同じ Wi-Fi に接続してください。\niPhone・iPad のコントロールセンターで「画面ミラーリング」を開き、\n")
            : Program.Text("같은 공유기에 연결하세요.\n아이폰·아이패드의 제어 센터에서 AirPlay 오디오 출력으로\n", "パソコンと同じ Wi-Fi に接続してください。\niPhone・iPad のコントロールセンターで AirPlay の音声出力を開き、\n");
        directions.Text = intro + ReceiverName + Program.Text(" 항목을 선택하세요.", "を選んでください。");
    }

    private void SetStoppedStatus()
    {
        status.Text = failure == null ? Program.Text("수신 중지됨", "受信停止中") : Program.Text("수신기 오류", "受信機エラー");
        format.Text = Program.Text("수신 형식  ·  —", "受信形式  ·  —");
        videoFormat.Text = NoVideoFormat;
        toggle.Text = Program.Text("수신 시작", "受信開始");
        toggle.Enabled = true;
        mode.Enabled = true;
        quality.Enabled = true;
        details.Visible = failure != null;
    }

    internal void StartReceiver()
    {
        string runtime = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime");
        string bin = Path.Combine(runtime, "bin");
        string plugins = Path.Combine(runtime, "lib", "gstreamer-1.0");
        string executable = Path.Combine(bin, "uxplay.exe");
        ready = false;
        stopping = false;
        audioConnected = false;
        videoConnected = false;
        sentVolume = volume.Value;
        awaitingVolume = false;
        recentOutput.Clear();
        failure = null;
        details.Visible = false;
        status.Text = Program.Text("수신기 시작 중…", "受信機を起動中…");
        format.Text = Program.Text("수신 형식  ·  —", "受信形式  ·  —");
        videoFormat.Text = NoVideoFormat;
        toggle.Text = Program.Text("수신 중지", "受信停止");
        toggle.Enabled = true;
        mode.Enabled = true;
        quality.Enabled = true;

        string videoArgs = mode.SelectedIndex == MirrorMode
            ? "-vs d3d11videosink -avdec -nofreeze" + QualityArguments[quality.SelectedIndex]
            : "-vs 0";

        var start = new ProcessStartInfo {
            FileName = executable,
            Arguments = "-n \"" + ReceiverName + "\" -nh -m " + deviceId + " -as wasapisink " + videoArgs,
            WorkingDirectory = bin,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.EnvironmentVariables["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.EnvironmentVariables["PC_AUDIO_MANAGED"] = "1";
        start.EnvironmentVariables["PC_AUDIO_VIDEO_CONTROLS"] = "1";
        start.EnvironmentVariables["PC_AUDIO_LANGUAGE"] = Program.Japanese ? "ja" : "ko";
        start.EnvironmentVariables["PC_AUDIO_VOLUME"] = sentVolume.ToString();
        start.EnvironmentVariables["PC_AUDIO_VIDEO_PINNED"] = videoPinned ? "1" : "0";
        start.EnvironmentVariables["GST_PLUGIN_PATH_1_0"] = plugins;
        start.EnvironmentVariables["GST_PLUGIN_SYSTEM_PATH_1_0"] = plugins;
        start.EnvironmentVariables["GST_PLUGIN_SCANNER"] = Path.Combine(runtime, "libexec", "gstreamer-1.0", "gst-plugin-scanner.exe");

        var process = new Process { StartInfo = start };
        process.OutputDataReceived += ReceiverOutput;
        process.ErrorDataReceived += ReceiverOutput;
        try
        {
            if (!File.Exists(executable)) throw new FileNotFoundException("압축을 모두 풀고 PC Audio.exe를 실행하세요.", executable);
            string cache = Path.Combine(Path.GetTempPath(), "PC Audio");
            Directory.CreateDirectory(cache);
            start.EnvironmentVariables["GST_REGISTRY"] = Path.Combine(cache, "gstreamer-1.28-registry-" + receiverNumber + ".bin");
            process.Start();
            receiver = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            deadline = DateTime.UtcNow.AddSeconds(30);
            timer.Start();
        }
        catch (Exception error)
        {
            failure = error.Message;
            if (receiver == process)
            {
                KillReceiver(process);
                receiver = null;
            }
            process.Dispose();
            SetStoppedStatus();
        }
    }

    private void ReceiverOutput(object sender, DataReceivedEventArgs args)
    {
        if (args.Data == null || IsDisposed || !dispatcher.IsHandleCreated) return;
        try
        {
            dispatcher.BeginInvoke(new Action(() => ShowOutput((Process)sender, args.Data)));
        }
        catch (InvalidOperationException)
        {
            // The window was closed while a line was being delivered.
        }
    }

    private void ShowOutput(Process process, string line)
    {
        const string videoFormatPrefix = "AirPlay video format ";
        const string volumeAckPrefix = "PC volume set to ";
        const string videoVolumePrefix = "PC video volume ";
        if (process != receiver) return;
        if (recentOutput.Count == 12) recentOutput.Dequeue();
        recentOutput.Enqueue(line.Length > 300 ? line.Substring(0, 300) : line);
        if (line.StartsWith(volumeAckPrefix, StringComparison.Ordinal))
        {
            int level;
            if (int.TryParse(line.Substring(volumeAckPrefix.Length), out level) && level == sentVolume)
                awaitingVolume = false;
        }
        else if (line == "PC video pinned 1" || line == "PC video pinned 0")
        {
            videoPinned = line.EndsWith("1", StringComparison.Ordinal);
        }
        else if (line.StartsWith(videoVolumePrefix, StringComparison.Ordinal))
        {
            int level;
            if (!awaitingVolume && volume.Value == sentVolume
                && int.TryParse(line.Substring(videoVolumePrefix.Length), out level)
                && level >= 0 && level <= 100)
            {
                sentVolume = level;
                volume.Value = level;
            }
        }

        if (stopping) return;
        if (line.StartsWith("AirPlay audio receiver ready on port ", StringComparison.Ordinal))
        {
            ready = true;
            ShowConnectionStatus();
        }
        else if (line.StartsWith("start audio connection, format ", StringComparison.Ordinal)
            || line.StartsWith("changed audio connection, format ", StringComparison.Ordinal))
        {
            audioConnected = true;
            ShowConnectionStatus();
            if (line.EndsWith("ALAC 44100/16/2", StringComparison.Ordinal))
                format.Text = Program.Text("수신 형식  ·  ALAC 무손실 / 44.1 kHz / 16비트 / 스테레오", "受信形式  ·  ALAC ロスレス / 44.1 kHz / 16 bit / ステレオ");
            else if (line.EndsWith("AAC-ELD 44100/2", StringComparison.Ordinal))
                format.Text = Program.Text("수신 형식  ·  AAC-ELD / 44.1 kHz / 스테레오", "受信形式  ·  AAC-ELD / 44.1 kHz / ステレオ");
            else if (line.EndsWith("AAC-LC 44100/2", StringComparison.Ordinal))
                format.Text = Program.Text("수신 형식  ·  AAC-LC / 44.1 kHz / 스테レオ", "受信形式  ·  AAC-LC / 44.1 kHz / ステレオ");
            else if (line.EndsWith("PCM 44100/16/2 S16LE", StringComparison.Ordinal))
                format.Text = Program.Text("수신 형식  ·  PCM / 44.1 kHz / 16비트 / 스테레오", "受信形式  ·  PCM / 44.1 kHz / 16 bit / ステレオ");
            else
                format.Text = Program.Text("수신 형식  ·  확인할 수 없음", "受信形式  ·  不明");
        }
        else if (line == "audio connection stopped")
        {
            audioConnected = false;
            format.Text = Program.Text("수신 형식  ·  —", "受信形式  ·  —");
            ShowConnectionStatus();
        }
        else if (line == "Begin streaming to GStreamer video pipeline")
        {
            videoConnected = true;
            ShowConnectionStatus();
        }
        else if (line == "AirPlay video connection stopped")
        {
            videoConnected = false;
            videoFormat.Text = NoVideoFormat;
            ShowConnectionStatus();
        }
        else if (line.StartsWith(videoFormatPrefix, StringComparison.Ordinal))
        {
            string[] values = line.Substring(videoFormatPrefix.Length).Split(' ');
            if (values.Length == 2 && (values[0] == "h264" || values[0] == "h265"))
            {
                string codec = values[0] == "h265" ? "HEVC (H.265)" : "H.264";
                videoFormat.Text = Program.Text("영상 수신  ·  ", "映像受信  ·  ") + values[1].Replace('x', '×') + " / " + codec;
            }
        }
    }

    private void ShowConnectionStatus()
    {
        if (videoConnected)
            status.Text = Program.Text("화면 미러링 중", "画面ミラーリング中");
        else
            status.Text = audioConnected ? Program.Text("오디오 연결됨", "音声接続中") : Program.Text("연결 대기 중", "接続待ち");
    }

    private void StopReceiver()
    {
        stopping = true;
        status.Text = Program.Text("수신기 종료 중…", "受信機を終了中…");
        toggle.Enabled = false;
        mode.Enabled = false;
        quality.Enabled = false;
        deadline = DateTime.UtcNow.AddSeconds(3);
        try { receiver.StandardInput.Close(); }
        catch (IOException) { KillReceiver(receiver); }
        catch (InvalidOperationException) { KillReceiver(receiver); }
    }

    private void RestartReceiverForSettings()
    {
        if (receiver == null || stopping) return;
        restartForSettings = true;
        StopReceiver();
    }

    private void CheckReceiver(object sender, EventArgs args)
    {
        if (receiver == null) return;
        if (receiver.HasExited)
        {
            receiver.WaitForExit();
            if (!stopping)
            {
                failure = ready
                    ? "오디오 장치나 연결을 확인한 뒤 다시 시작하세요."
                    : "수신기를 시작하지 못했습니다. 종료 코드 " + receiver.ExitCode;
            }
            receiver.Dispose();
            receiver = null;
            timer.Stop();
            if (restartForSettings)
            {
                restartForSettings = false;
                StartReceiver();
            }
            else
                SetStoppedStatus();
        }
        else if ((!ready || stopping) && DateTime.UtcNow >= deadline)
        {
            if (stopping)
                KillReceiver(receiver);
            else
            {
                StopReceiver();
                failure = "수신기를 30초 안에 시작하지 못했습니다.";
            }
        }
        else if (ready && !stopping && !awaitingVolume && sentVolume != volume.Value)
        {
            try
            {
                // The receiver reads one byte per setting, 1 through 101 for 0% through 100%.
                Stream input = receiver.StandardInput.BaseStream;
                input.WriteByte((byte)(volume.Value + 1));
                input.Flush();
                sentVolume = volume.Value;
                awaitingVolume = true;
            }
            catch (IOException)
            {
                StopReceiver();
                failure = "수신기에 볼륨 설정을 전달하지 못했습니다. 수신을 다시 시작하세요.";
            }
        }
    }

    private static void KillReceiver(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException)
        {
            // The receiver exited before it could be stopped.
        }
    }

    internal void BeginShutdown()
    {
        timer.Stop();
        restartForSettings = false;
        if (receiver != null && !stopping) StopReceiver();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            BeginShutdown();
            if (receiver != null)
            {
                int remaining = Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!receiver.WaitForExit(remaining))
                {
                    KillReceiver(receiver);
                    receiver.WaitForExit(1000);
                }
                receiver.Dispose();
                receiver = null;
            }
            timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
