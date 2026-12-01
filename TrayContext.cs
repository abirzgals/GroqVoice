using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Media;
using System.Windows.Forms;

namespace GroqVoice;

public sealed class TrayContext : ApplicationContext
{
    private readonly Config _cfg;
    private readonly Hotkey _hotkey;
    private readonly Recorder _rec = new();
    private readonly Groq _groq;
    private readonly LocalStt _local = new();
    private readonly History _history;
    private readonly NotifyIcon _tray;
    private readonly SynchronizationContext _ui;

    private readonly Icon _idleIcon;
    private readonly Icon _recIcon;
    private readonly Icon _busyIcon;

    private CancellationTokenSource? _busyCts;
    private volatile bool _busy;
    private volatile bool _snipping;     // overlay is currently up
    private Bitmap? _lastSnipBitmap;
    private Action? _balloonAction;

    private ToolStripMenuItem? _headerItem;
    private ToolStripMenuItem? _assignVoiceItem;
    private ToolStripMenuItem? _assignShotItem;
    private ToolStripMenuItem? _recentItem;
    private HistoryForm? _historyForm;
    private SettingsForm? _settingsForm;
    private ToolStripMenuItem? _engineGroqItem;
    private ToolStripMenuItem? _engineLocalItem;
    private ToolStripMenuItem? _modelItem;

    public TrayContext(Config cfg)
    {
        _cfg = cfg;
        _groq = new Groq(cfg);
        _history = new History(cfg.HistorySize);
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _idleIcon = MakeDotIcon(Color.FromArgb(80, 200, 120));     // green
        _recIcon  = MakeDotIcon(Color.FromArgb(220, 60, 60));      // red
        _busyIcon = MakeDotIcon(Color.FromArgb(240, 180, 40));     // amber

        // The menu is built after _hotkey exists — its header shows the live combos.
        _tray = new NotifyIcon
        {
            Icon = _idleIcon,
            Visible = true,
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            var a = _balloonAction; _balloonAction = null;
            try { a?.Invoke(); } catch (Exception ex) { Log.Error("balloon action failed", ex); }
        };
        _tray.BalloonTipClosed += (_, _) => _balloonAction = null;

        Recorder.LogDevices(_cfg.InputDeviceContains);

        Vocabulary.EnsureFileExists();
        var (_, vocabCount) = Vocabulary.LoadPrompt();
        Log.Info($"vocabulary: {vocabCount} terms loaded from {Vocabulary.Path}");

        _hotkey = new Hotkey
        {
            PttHoldMs = Math.Max(50, _cfg.PttHoldMs),
            DoubleTapWindowMs = Math.Max(150, _cfg.DoubleTapWindowMs),
            VoiceCombo = HotkeyCombo.Parse(_cfg.VoiceHotkey, HotkeyCombo.VoiceDefault),
            ScreenshotCombo = HotkeyCombo.Parse(_cfg.ScreenshotHotkey, HotkeyCombo.ScreenshotDefault),
        };
        Log.Info($"hotkeys: dictation={_hotkey.VoiceCombo} screenshot={_hotkey.ScreenshotCombo}");
        _hotkey.ChordPressed  += OnChordPressed;
        _hotkey.ChordReleased += OnChordReleased;
        _hotkey.ScreenshotTriggered += OnScreenshotTriggered;
        _rec.LimitReached += OnRecordingLimit;

        _tray.ContextMenuStrip = BuildMenu();
        RefreshHotkeyLabels();

        _local.SetUnloadAfterMinutes(_cfg.LocalUnloadAfterMinutes);
        if (_cfg.UsesLocalEngine)
        {
            // Load at startup so the first dictation is as quick as the next one.
            // A missing model is not nagged about here — the user picks the engine
            // in the menu, and that is where the download is offered.
            if (_local.IsModelInstalled) _local.WarmUpInBackground();
            else Log.Warn("engine=parakeet but the model is not downloaded — dictation will use Groq");
        }

        if (_cfg.Autostart) Autostart.Enable(Application.ExecutablePath);
    }

    private ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();

        _headerItem = new ToolStripMenuItem("GroqVoice") { Enabled = false };
        m.Items.Add(_headerItem);
        m.Items.Add(new ToolStripSeparator());

        _assignVoiceItem = new ToolStripMenuItem("Assign dictation hotkey…");
        _assignVoiceItem.Click += (_, _) => AssignHotkey(screenshot: false);
        m.Items.Add(_assignVoiceItem);

        _assignShotItem = new ToolStripMenuItem("Assign screenshot hotkey…");
        _assignShotItem.Click += (_, _) => AssignHotkey(screenshot: true);
        m.Items.Add(_assignShotItem);

        m.Items.Add(new ToolStripSeparator());

        var engine = new ToolStripMenuItem("Recognition");
        _engineGroqItem = new ToolStripMenuItem("Groq (cloud Whisper)");
        _engineGroqItem.Click += (_, _) => SetEngine("groq");
        _engineLocalItem = new ToolStripMenuItem("Parakeet v3 (on this PC)");
        _engineLocalItem.Click += (_, _) => SetEngine("parakeet");
        _modelItem = new ToolStripMenuItem("Download model…");
        _modelItem.Click += (_, _) => ModelMenuClicked();
        engine.DropDownItems.AddRange(new ToolStripItem[]
        {
            _engineGroqItem, _engineLocalItem, new ToolStripSeparator(), _modelItem,
        });
        engine.DropDownOpening += (_, _) => RefreshEngineLabels();
        m.Items.Add(engine);

        _recentItem = new ToolStripMenuItem("Recent");
        _recentItem.DropDownOpening += (_, _) => FillRecent();
        m.Items.Add(_recentItem);

        var pasteLast = new ToolStripMenuItem("Paste last again");
        pasteLast.Click += (_, _) => PasteEntry(_history.Latest);
        m.Items.Add(pasteLast);

        var history = new ToolStripMenuItem("History…");
        history.Click += (_, _) => ShowHistory();
        m.Items.Add(history);

        m.Items.Add(new ToolStripSeparator());

        var settings = new ToolStripMenuItem("Settings…");
        settings.Click += (_, _) => ShowSettings();
        m.Items.Add(settings);

        var setup = new ToolStripMenuItem("Setup / change API key…");
        setup.Click += (_, _) =>
        {
            try
            {
                using var f = new SetupForm(_cfg);
                f.ShowDialog();
            }
            catch (Exception ex) { Log.Error("setup dialog failed", ex); ShowBalloon("Setup failed", ex.Message, ToolTipIcon.Error); }
        };
        m.Items.Add(setup);

        var openCfg = new ToolStripMenuItem("Open config (advanced)…");
        openCfg.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{Config.Path}\"") { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("open config failed", ex); ShowBalloon("Failed to open config", ex.Message, ToolTipIcon.Error); }
        };
        m.Items.Add(openCfg);

        var openVocab = new ToolStripMenuItem("Open vocabulary…");
        openVocab.Click += (_, _) =>
        {
            try
            {
                Vocabulary.EnsureFileExists();
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{Vocabulary.Path}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Error("open vocabulary failed", ex); ShowBalloon("Failed to open vocabulary", ex.Message, ToolTipIcon.Error); }
        };
        m.Items.Add(openVocab);

        var openLog = new ToolStripMenuItem("Open log");
        openLog.Click += (_, _) =>
        {
            try
            {
                if (!File.Exists(Log.Path)) File.WriteAllText(Log.Path, "");
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{Log.Path}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { ShowBalloon("Failed to open log", ex.Message, ToolTipIcon.Error); }
        };
        m.Items.Add(openLog);

        var openFolder = new ToolStripMenuItem("Open data folder");
        openFolder.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Config.Dir}\"") { UseShellExecute = true }); }
            catch { }
        };
        m.Items.Add(openFolder);

        var annotate = new ToolStripMenuItem("Annotate last snip");
        annotate.Click += (_, _) =>
        {
            if (_lastSnipBitmap == null)
                ShowBalloon("No snip yet", "Press Win+Ctrl+Alt to take a screenshot first.", ToolTipIcon.Info);
            else
                OpenAnnotator(_lastSnipBitmap);
        };
        m.Items.Add(annotate);

        var mics = new ToolStripMenuItem("Microphone");
        mics.DropDownOpening += (_, _) => RebuildMicMenu(mics);
        m.Items.Add(mics);

        var keepClip = new ToolStripMenuItem("Keep dictated text in clipboard")
        {
            CheckOnClick = true,
            Checked = !_cfg.RestoreClipboardAfterPaste,
            ToolTipText = "When on, the recognised text stays on the clipboard so you can re-paste it (needed for Chrome RDP / RDP). When off, the previous clipboard is restored.",
        };
        keepClip.CheckedChanged += (_, _) =>
        {
            _cfg.RestoreClipboardAfterPaste = !keepClip.Checked;
            try { _cfg.Save(); } catch (Exception ex) { Log.Warn($"save keepClipboard failed: {ex.Message}"); }
            Log.Info($"keepDictatedTextInClipboard={keepClip.Checked} (restoreAfterPaste={_cfg.RestoreClipboardAfterPaste})");
        };
        m.Items.Add(keepClip);

        var typeMode = new ToolStripMenuItem("Type text instead of pasting")
        {
            CheckOnClick = true,
            Checked = string.Equals(_cfg.PasteMode?.Trim(), "type", StringComparison.OrdinalIgnoreCase),
            ToolTipText = "Sends the text as keystrokes rather than Ctrl+V. Slower, but it does not "
                        + "depend on a remote desktop syncing its clipboard in time. Takes effect immediately.",
        };
        typeMode.CheckedChanged += (_, _) =>
        {
            _cfg.PasteMode = typeMode.Checked ? "type" : "auto";
            try { _cfg.Save(); } catch (Exception ex) { Log.Warn($"save pasteMode failed: {ex.Message}"); }
            Log.Info($"pasteMode={_cfg.PasteMode}");
        };
        m.Items.Add(typeMode);

        var auto = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = Autostart.IsEnabled() };
        auto.CheckedChanged += (_, _) =>
        {
            try
            {
                if (auto.Checked) Autostart.Enable(Application.ExecutablePath);
                else Autostart.Disable();
                _cfg.Autostart = auto.Checked;
                _cfg.Save();
            }
            catch (Exception ex) { Log.Error("autostart toggle failed", ex); ShowBalloon("Autostart change failed", ex.Message, ToolTipIcon.Error); }
        };
        m.Items.Add(auto);

        m.Items.Add(new ToolStripSeparator());
        var quit = new ToolStripMenuItem("Quit");
        quit.Click += (_, _) => ExitThread();
        m.Items.Add(quit);

        return m;
    }

    private void RebuildMicMenu(ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();

        var def = new ToolStripMenuItem("(system default)")
        {
            Checked = string.IsNullOrWhiteSpace(_cfg.InputDeviceContains),
        };
        def.Click += (_, _) => SelectMic("");
        parent.DropDownItems.Add(def);
        parent.DropDownItems.Add(new ToolStripSeparator());

        var names = Recorder.ListDeviceNames();
        for (int i = 0; i < names.Count; i++)
        {
            var name = names[i];
            var item = new ToolStripMenuItem(name)
            {
                Checked = !string.IsNullOrWhiteSpace(_cfg.InputDeviceContains)
                    && name.Contains(_cfg.InputDeviceContains, StringComparison.OrdinalIgnoreCase),
            };
            string captured = name;
            item.Click += (_, _) => SelectMic(captured);
            parent.DropDownItems.Add(item);
        }
    }

    private void SelectMic(string nameContains)
    {
        _cfg.InputDeviceContains = nameContains;
        _cfg.Save();
        Log.Info($"mic switched via tray: '{(string.IsNullOrEmpty(nameContains) ? "(default)" : nameContains)}'");
        ShowBalloon("Microphone changed",
            string.IsNullOrEmpty(nameContains) ? "Now using system default input." : $"Now using: {nameContains}",
            ToolTipIcon.Info);
    }

    /// <summary>Mirrors the live combos into the tray tooltip and the menu labels.</summary>
    private void RefreshHotkeyLabels()
    {
        var voice = _hotkey.VoiceCombo;
        var shot = _hotkey.ScreenshotCombo;

        _tray.Text = Truncate($"GroqVoice — hold {voice} to dictate", 63);
        if (_headerItem != null) _headerItem.Text = $"Dictate {voice}   ·   Snip {shot}";
        if (_assignVoiceItem != null) _assignVoiceItem.Text = $"Assign dictation hotkey…  ({voice})";
        if (_assignShotItem != null) _assignShotItem.Text = $"Assign screenshot hotkey…  ({shot})";
    }

    // NotifyIcon.Text throws above 63 characters.
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>The last few results, so the usual case never needs the window.</summary>
    private void FillRecent()
    {
        if (_recentItem == null) return;
        _recentItem.DropDownItems.Clear();

        var recent = _history.Entries.Reverse().Take(10).ToArray();
        if (recent.Length == 0)
        {
            _recentItem.DropDownItems.Add(new ToolStripMenuItem("(nothing yet)") { Enabled = false });
            return;
        }
        foreach (var entry in recent)
        {
            var item = new ToolStripMenuItem($"{entry.Time:HH:mm}  {entry.OneLine(55)}");
            item.Click += (_, _) => PasteEntry(entry);
            _recentItem.DropDownItems.Add(item);
        }
    }

    /// <summary>
    /// Pastes a past result into whatever is focused now. The menu belongs to the
    /// tray, which does not take the foreground, so no window has to be restored.
    /// </summary>
    private void PasteEntry(HistoryEntry? entry)
    {
        if (entry == null) { ShowBalloon("GroqVoice", "Nothing dictated yet.", ToolTipIcon.Info); return; }
        Paster.Paste(entry.Text, restoreClipboard: _cfg.RestoreClipboardAfterPaste, options: BuildPasteOptions());
    }

    private void ShowHistory()
    {
        if (_historyForm is { IsDisposed: false })
        {
            _historyForm.RememberForegroundWindow(ForegroundApp.Current());
            _historyForm.Activate();
            return;
        }
        _historyForm = new HistoryForm(_history, BuildPasteOptions, _cfg.RestoreClipboardAfterPaste);
        _historyForm.RememberForegroundWindow(ForegroundApp.Current());
        _historyForm.FormClosed += (_, _) => _historyForm = null;
        _historyForm.Show();
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false }) { _settingsForm.Activate(); return; }

        _settingsForm = new SettingsForm(_cfg);
        _settingsForm.Changed += ApplySettings;
        _settingsForm.ModelRequested += () =>
        {
            ModelMenuClicked();
            _settingsForm?.RefreshModelStatus();
        };
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
    }

    /// <summary>
    /// Re-applies the config to everything holding runtime state. Called after any
    /// edit in the settings window, so a change is live without a restart.
    /// </summary>
    private void ApplySettings()
    {
        _hotkey.PttHoldMs = Math.Max(50, _cfg.PttHoldMs);
        _hotkey.DoubleTapWindowMs = Math.Max(150, _cfg.DoubleTapWindowMs);
        _history.Limit = _cfg.HistorySize;
        _local.SetUnloadAfterMinutes(_cfg.LocalUnloadAfterMinutes);
        if (_cfg.UsesLocalEngine) _local.WarmUpInBackground(); else _local.Unload();
        RefreshEngineLabels();
        RefreshHotkeyLabels();
    }

    /// <summary>
    /// Editing a selection needs a language model to decide what was asked, so
    /// without a Groq key the Ctrl+C probe would cost a keystroke for nothing.
    /// </summary>
    private bool CanEditSelection => _cfg.EditSelection && !string.IsNullOrWhiteSpace(_cfg.GroqApiKey);

    private void RefreshEngineLabels()
    {
        bool local = _cfg.UsesLocalEngine;
        bool installed = ModelDownload.IsInstalled;

        if (_engineGroqItem != null) _engineGroqItem.Checked = !local;
        if (_engineLocalItem != null)
        {
            _engineLocalItem.Checked = local;
            _engineLocalItem.Text = installed
                ? "Parakeet v3 (on this PC)"
                : $"Parakeet v3 (on this PC) — needs a {ModelDownload.DownloadMB} MB download";
        }
        if (_modelItem != null)
            _modelItem.Text = installed ? "Delete downloaded model…" : "Download model…";
    }

    /// <summary>
    /// Switches engines. Choosing the local one without the model offers the
    /// download; declining leaves the engine on Groq rather than on a setting
    /// that cannot work.
    /// </summary>
    private void SetEngine(string engine)
    {
        bool wantsLocal = string.Equals(engine, "parakeet", StringComparison.OrdinalIgnoreCase);
        if (wantsLocal && !ModelDownload.IsInstalled)
        {
            bool accepted = ModelDownloadForm.Prompt(null, onInstalled: () =>
            {
                _cfg.SttEngine = "parakeet";
                _cfg.Save();
                _local.WarmUpInBackground();
                RefreshEngineLabels();
                ShowBalloon("GroqVoice", "Local recognition is ready — dictation no longer leaves this PC.",
                            ToolTipIcon.Info);
                Log.Info("engine switched to parakeet (model downloaded)");
            });
            if (!accepted) Log.Info("local engine declined at the download prompt");
            return;
        }

        _cfg.SttEngine = wantsLocal ? "parakeet" : "groq";
        _cfg.Save();
        if (wantsLocal) _local.WarmUpInBackground(); else _local.Unload();
        RefreshEngineLabels();
        Log.Info($"engine switched to {_cfg.SttEngine}");
    }

    private void ModelMenuClicked()
    {
        if (!ModelDownload.IsInstalled)
        {
            ModelDownloadForm.Prompt(null, onInstalled: () =>
            {
                RefreshEngineLabels();
                if (_cfg.UsesLocalEngine) _local.WarmUpInBackground();
            });
            return;
        }

        var answer = MessageBox.Show(
            $"Delete the downloaded Parakeet model?\n\n{ModelDownload.ModelDir}\n\n" +
            "Recognition switches back to Groq. You can download it again later.",
            "GroqVoice — delete local model", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer != DialogResult.Yes) return;

        try
        {
            _local.Unload();
            ModelDownload.Remove();
            if (_cfg.UsesLocalEngine) { _cfg.SttEngine = "groq"; _cfg.Save(); }
            RefreshEngineLabels();
        }
        catch (Exception ex)
        {
            Log.Error("could not delete the model", ex);
            MessageBox.Show(ex.Message, "GroqVoice", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private PasteOptions BuildPasteOptions() => new()
    {
        Mode = _cfg.PasteMode?.Trim().ToLowerInvariant() switch
        {
            "type" => GroqVoice.PasteMode.Type,
            "paste" => GroqVoice.PasteMode.Paste,
            _ => GroqVoice.PasteMode.Auto,
        },
        RemoteDelayMs = Math.Clamp(_cfg.RemotePasteDelayMs, 0, 5000),
        NudgeFocus = _cfg.RemoteClipboardFocusNudge,
        RemoteWindowMarkers = _cfg.RemoteWindowMarkers,
    };

    private void AssignHotkey(bool screenshot)
    {
        var name = screenshot ? "screenshot" : "dictation";
        var current = screenshot ? _hotkey.ScreenshotCombo : _hotkey.VoiceCombo;
        try
        {
            HotkeyCombo picked;
            using (var f = new HotkeyCaptureForm(_hotkey, name, current))
            {
                if (f.ShowDialog() != DialogResult.OK) { Log.Info($"hotkey assign cancelled ({name})"); return; }
                picked = f.Result;
            }

            if (!picked.IsUsable)
            {
                ShowBalloon("Hotkey not saved", $"{picked} can't be used on its own.", ToolTipIcon.Warning);
                return;
            }

            var other = screenshot ? _hotkey.VoiceCombo : _hotkey.ScreenshotCombo;
            if (picked == other)
            {
                ShowBalloon("Hotkey not saved",
                    $"{picked} is already assigned to the other action.", ToolTipIcon.Warning);
                return;
            }

            if (screenshot) { _hotkey.ScreenshotCombo = picked; _cfg.ScreenshotHotkey = picked.ToString(); }
            else            { _hotkey.VoiceCombo     = picked; _cfg.VoiceHotkey      = picked.ToString(); }

            _cfg.Save();
            Log.Info($"hotkey assigned: {name} = {picked}");
            RefreshHotkeyLabels();
            ShowBalloon("Hotkey saved", $"{name}: {picked}", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Error($"hotkey assign failed ({name})", ex);
            ShowBalloon("Hotkey assign failed", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OnScreenshotTriggered()
    {
        // Hook callback runs on the UI thread already, but defer the modal
        // dialog to the next message-pump tick so we return from the hook
        // promptly (Windows unhooks slow callbacks).
        _ui.Post(_ => RunSnipping(), null);
    }

    private void RunSnipping()
    {
        // ShowDialog() below runs a nested message loop, so the keyboard hook keeps
        // firing while the overlay is up and another chord would stack a second
        // overlay on top of this one. One snip at a time; later chords are dropped.
        if (_snipping) { Log.Info("snip already in progress — chord ignored"); return; }
        _snipping = true;
        try { RunSnippingCore(); }
        finally { _snipping = false; }
    }

    private void RunSnippingCore()
    {
        if (_busy) Log.Info("snip triggered while busy — proceeding anyway");
        Log.Info("screenshot snip: opening overlay");
        Bitmap? cropped = null;
        try
        {
            using var form = new SnippingForm();
            var dr = form.ShowDialog();
            // The form hands its crop over rather than keeping it; a clone here left
            // the original for the finalizer.
            if (dr == DialogResult.OK && form.Result != null)
                cropped = form.Result;
        }
        catch (Exception ex) { Log.Error("snip overlay failed", ex); ShowBalloon("Snip failed", ex.Message, ToolTipIcon.Error); return; }

        if (cropped == null)
        {
            Log.Info("snip cancelled");
            return;
        }

        try
        {
            ClipboardImage.Set(cropped);
            Log.Info($"snip copied to clipboard: {cropped.Width}×{cropped.Height}");
            if (_cfg.PlayFeedbackSounds) Click.Low();

            // Remember the snip so the tray menu item / future balloon click can open it.
            _lastSnipBitmap?.Dispose();
            _lastSnipBitmap = (Bitmap)cropped.Clone();

            if (_cfg.AutoOpenAnnotator)
            {
                Log.Info("auto-opening annotator (autoOpenAnnotator=true)");
                OpenAnnotator(_lastSnipBitmap);
            }
            else
            {
                Log.Info("showing balloon (Win11 may route to Action Center if Focus Assist is on)");
                ShowActionableBalloon(
                    "Screenshot copied",
                    "Click here to annotate (arrows, marker, pencil) — clipboard updates live.",
                    () => OpenAnnotator(_lastSnipBitmap));
            }
        }
        catch (Exception ex)
        {
            Log.Error("clipboard set image failed", ex);
            ShowBalloon("Snip clipboard error", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            cropped.Dispose();
        }
    }

    private void OpenAnnotator(Bitmap? src)
    {
        if (src == null) return;
        try
        {
            var form = new AnnotatorForm(src);
            form.Show();
        }
        catch (Exception ex)
        {
            Log.Error("annotator open failed", ex);
            ShowBalloon("Annotator failed", ex.Message, ToolTipIcon.Error);
        }
    }

    /// <summary>Show a balloon and attach a one-shot callback for when the user clicks it.</summary>
    private void ShowActionableBalloon(string title, string body, Action onClick)
    {
        _balloonAction = onClick;
        try { _tray.ShowBalloonTip(8000, title, body, ToolTipIcon.Info); }
        catch { _balloonAction = null; }
    }

    private void OnChordPressed()
    {
        if (_busy) { Log.Info("chord pressed but busy, ignoring"); return; }
        // While the snip overlay is up we are fully in photo mode — Win+Ctrl must
        // not quietly start a recording behind it.
        if (_snipping) { Log.Info("chord pressed while snipping, ignoring"); return; }
        try
        {
            _rec.Start(_cfg.InputDeviceContains, _cfg.MaxRecording);
            Log.Info("recording started");
            _ui.Post(_ => { _tray.Icon = _recIcon; _tray.Text = "GroqVoice — recording…"; }, null);
            if (_cfg.PlayFeedbackSounds) Click.High();
        }
        catch (Exception ex)
        {
            Log.Error("mic start failed", ex);
            _ui.Post(_ => ShowBalloon("Mic error", ex.Message, ToolTipIcon.Error), null);
        }
    }

    /// <summary>
    /// The take reached <see cref="Config.MaxRecording"/> — most likely a toggle left
    /// on. It ends the way a stop tap would, so the hotkey stays in step, and what
    /// was said is transcribed as usual. Raised on the capture thread.
    /// </summary>
    private void OnRecordingLimit()
    {
        _ui.Post(_ =>
        {
            if (!_rec.IsRecording || !_rec.AtLimit) return;   // already stopped, or a newer take
            var minutes = _cfg.MaxRecording.TotalMinutes;
            Log.Warn($"recording reached the {minutes:0.#}-minute limit — stopping it");
            ShowBalloon("Recording stopped",
                $"A dictation can run {minutes:0.#} minutes at most. What was said is being transcribed.",
                ToolTipIcon.Warning);
            if (!_hotkey.EndDictation()) OnChordReleased(clean: true);
        }, null);
    }

    private void OnChordReleased(bool clean)
    {
        if (!_rec.IsRecording) return;
        byte[]? wav = null;
        try { wav = _rec.Stop(); }
        catch (Exception ex)
        {
            Log.Error("recorder stop failed", ex);
            _ui.Post(_ => ShowBalloon("Recorder error", ex.Message, ToolTipIcon.Error), null);
        }

        if (!clean)
        {
            Log.Info("chord released with third-key dirty flag — discarding audio");
            _ui.Post(_ => { _tray.Icon = _idleIcon; _tray.Text = "GroqVoice — ready"; }, null);
            return;
        }

        if (wav is null)
        {
            Log.Info("no audio captured, skipping");
            _ui.Post(_ => { _tray.Icon = _idleIcon; _tray.Text = "GroqVoice — ready"; }, null);
            return;
        }

        // 44-byte WAV header, 16 kHz mono 16-bit = 32000 bytes/sec
        const int BytesPerSec = 16000 * 2;
        double seconds = (double)Math.Max(0, wav.Length - 44) / BytesPerSec;
        int peak = _rec.LastPeakAbs;
        double peakPct = peak * 100.0 / 32768.0;
        Log.Info($"recording stopped: {seconds:0.00}s, {wav.Length} bytes, peak={peak} ({peakPct:0.00}%)");

        if (seconds < _cfg.MinRecordingSeconds)
        {
            Log.Info($"too short ({seconds:0.00}s < {_cfg.MinRecordingSeconds:0.00}s) — not sending to Groq");
            _ui.Post(_ => { _tray.Icon = _idleIcon; _tray.Text = "GroqVoice — ready"; }, null);
            return;
        }
        if (peakPct < _cfg.SilencePeakPercent)
        {
            Log.Info($"silent (peak {peakPct:0.00}% < {_cfg.SilencePeakPercent:0.00}%) — not sending to Groq");
            _ui.Post(_ => { _tray.Icon = _idleIcon; _tray.Text = "GroqVoice — ready"; }, null);
            return;
        }

        _ui.Post(_ => { _tray.Icon = _busyIcon; _tray.Text = "GroqVoice — processing…"; }, null);

        if (_cfg.SaveLastWav)
        {
            try
            {
                var wavPath = System.IO.Path.Combine(Config.Dir, "last.wav");
                File.WriteAllBytes(wavPath, wav);
                Log.Info($"saved debug wav to {wavPath}");
            }
            catch (Exception ex) { Log.Warn($"could not save last.wav: {ex.Message}"); }
        }

        _busy = true;
        _busyCts = new CancellationTokenSource();
        var ct = _busyCts.Token;

        // fire-and-forget pipeline; UI updates marshalled via _ui.Post
        _ = Task.Run(async () =>
        {
            try
            {
                // Read the selection while the audio is still being recognized:
                // the Ctrl+C probe costs ~20 ms and would otherwise be felt.
                var selectionTask = Task.Run(() => CanEditSelection ? Selection.TryRead() : null, ct);

                var transcript = await TranscribeAsync(wav, ct).ConfigureAwait(false);
                Log.Info($"STT result: \"{Snip(transcript)}\"");
                var selection = await selectionTask.ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(transcript)) return;

                bool isTask = LeadsWithTaskKeyword(transcript, _cfg.TaskKeywords, _cfg.TaskKeywordMaxWordPosition, out var stripped);
                string output;
                var kind = TakeKind.Dictation;
                string? source = null;

                if (!string.IsNullOrWhiteSpace(selection))
                {
                    // Something was selected: the utterance is an instruction about
                    // it ("сделай короче") or its replacement — the model decides,
                    // and either way the result lands on top of the selection.
                    Log.Info($"edit mode → chat: {selection!.Length} chars selected, said \"{Snip(transcript)}\"");
                    output = await _groq.ChatAsync(
                        Groq.EditSelectionUserMessage(selection, isTask ? stripped : transcript),
                        Groq.EditSelectionSystemPrompt, ct).ConfigureAwait(false);
                    output = output.Trim();
                    kind = TakeKind.Edit;
                    source = selection;
                    Log.Info($"edit result: \"{Snip(output)}\"");
                }
                else if (isTask)
                {
                    Log.Info($"task mode → chat: \"{Snip(stripped)}\"");
                    output = await _groq.ChatAsync(stripped, ct).ConfigureAwait(false);
                    output = output.Trim();
                    kind = TakeKind.Task;
                    source = transcript;
                    Log.Info($"chat result: \"{Snip(output)}\"");
                }
                else
                {
                    output = transcript.Trim();
                    var cleaned = await CleanupAsync(output, ct).ConfigureAwait(false);
                    if (cleaned != null && cleaned != output)
                    {
                        Log.Info($"cleaned: \"{Snip(cleaned)}\"");
                        source = output;
                        output = cleaned;
                    }
                }

                if (!string.IsNullOrEmpty(output))
                {
                    _history.Add(output, kind, source);
                    _ui.Post(_ => Paster.Paste(output,
                        restoreClipboard: _cfg.RestoreClipboardAfterPaste,
                        options: BuildPasteOptions()), null);
                }

                if (_cfg.PlayFeedbackSounds) Click.Low();
            }
            catch (Exception ex)
            {
                Log.Error("groq pipeline failed", ex);
                _ui.Post(_ => ShowBalloon("Groq error", ex.Message, ToolTipIcon.Error), null);
            }
            finally
            {
                _busy = false;
                _busyCts?.Dispose();
                _busyCts = null;
                _ui.Post(_ => { _tray.Icon = _idleIcon; _tray.Text = "GroqVoice — ready"; }, null);
            }
        });
    }

    /// <summary>How long a clean-up may take before the raw transcript is pasted instead.</summary>
    private const int CleanupTimeoutMs = 4000;

    /// <summary>After a failed clean-up, stop trying for this long.</summary>
    private static readonly TimeSpan CleanupCooldown = TimeSpan.FromSeconds(60);
    private DateTime _cleanupBlockedUntil = DateTime.MinValue;

    /// <summary>
    /// Tidies punctuation and misheard words in plain dictation, when a model can
    /// be reached. Every failure path returns null, which means "paste what was
    /// said" — being offline must cost nothing but the clean-up itself, so after
    /// one failure the next minute of dictation skips the attempt entirely rather
    /// than waiting on the network again.
    /// </summary>
    private async Task<string?> CleanupAsync(string transcript, CancellationToken ct)
    {
        if (!_cfg.CleanupTranscript || string.IsNullOrWhiteSpace(_cfg.GroqApiKey)) return null;
        // One or two words carry no punctuation worth fixing, and a short phrase is
        // where a model is most tempted to "answer" instead.
        if (transcript.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 3) return null;

        if (DateTime.UtcNow < _cleanupBlockedUntil)
        {
            Log.Info("cleanup skipped: still in cooldown after the last failure");
            return null;
        }

        var (vocabulary, _) = Vocabulary.LoadPrompt();
        var result = await _groq.CleanupAsync(transcript, vocabulary, CleanupTimeoutMs, ct).ConfigureAwait(false);
        // Back off only when nothing answered; a rejected answer means the network
        // is fine and the next sentence deserves its own attempt.
        _cleanupBlockedUntil = result.Reachable ? DateTime.MinValue : DateTime.UtcNow + CleanupCooldown;
        return result.Text;
    }

    /// <summary>
    /// Runs the audio through the configured engine. Whichever one is chosen, a
    /// failure falls back to the other when <see cref="Config.SttFallback"/> is on:
    /// a missing model or a dead network should cost a second, not the dictation.
    /// </summary>
    private async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct)
    {
        bool local = _cfg.UsesLocalEngine;
        // The local engine takes no prompt, so vocabulary terms are applied to its
        // output as plain text instead; Groq keeps getting them as a Whisper prompt.
        var (vocabPrompt, vocabCount) = Vocabulary.LoadPrompt();

        try
        {
            if (local)
            {
                var text = await Task.Run(() => _local.Transcribe(wav, ct), ct).ConfigureAwait(false);
                return Vocabulary.ApplyAliases(text);
            }

            if (vocabCount > 0)
                Log.Info($"vocabulary: {vocabCount} terms ({vocabPrompt.Length} chars) sent as Whisper prompt");
            return await _groq.TranscribeAsync(wav, vocabPrompt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && _cfg.SttFallback)
        {
            Log.Warn($"{(local ? "local" : "Groq")} STT failed ({ex.Message}) — falling back to " +
                     $"{(local ? "Groq" : "local")}");
            if (local)
                return await _groq.TranscribeAsync(wav, vocabPrompt, ct).ConfigureAwait(false);

            var text = await Task.Run(() => _local.Transcribe(wav, ct), ct).ConfigureAwait(false);
            return Vocabulary.ApplyAliases(text);
        }
    }

    private static string Snip(string s, int n = 200) =>
        s.Length <= n ? s.Replace("\r", " ").Replace("\n", " ⏎ ")
                       : s[..n].Replace("\r", " ").Replace("\n", " ⏎ ") + "…";

    /// <summary>
    /// Returns true if any keyword (case-insensitive whole-word match) appears
    /// among the first <paramref name="maxWords"/> words of the transcript.
    /// Out parameter <paramref name="remainder"/> is everything AFTER the matched keyword,
    /// with leading separators trimmed.
    /// </summary>
    private static bool LeadsWithTaskKeyword(string text, string[] keywords, int maxWords, out string remainder)
    {
        remainder = text;
        if (string.IsNullOrWhiteSpace(text) || maxWords <= 0) return false;

        int pos = 0;
        int len = text.Length;
        int wordIdx = 0;

        while (pos < len && wordIdx < maxWords)
        {
            // skip whitespace + punctuation between words
            while (pos < len && !IsWordChar(text[pos])) pos++;
            if (pos >= len) break;

            int wStart = pos;
            while (pos < len && IsWordChar(text[pos])) pos++;
            int wEnd = pos;
            wordIdx++;

            ReadOnlySpan<char> word = text.AsSpan(wStart, wEnd - wStart);
            foreach (var kw in keywords)
            {
                if (string.IsNullOrWhiteSpace(kw)) continue;
                if (word.Equals(kw.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    // remainder begins after this word, skipping any "  : , — - ." filler
                    int r = wEnd;
                    while (r < len && (char.IsWhiteSpace(text[r]) || ":,.;—-".IndexOf(text[r]) >= 0))
                        r++;
                    remainder = text.Substring(r);
                    return remainder.Length > 0;
                }
            }
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '\'';

    private void ShowBalloon(string title, string body, ToolTipIcon icon)
    {
        try { _tray.ShowBalloonTip(4000, title, body, icon); } catch { }
    }

    private static Icon MakeDotIcon(Color c)
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var b = new SolidBrush(c);
            g.FillEllipse(b, 2, 2, 12, 12);
            using var pen = new Pen(Color.FromArgb(40, 0, 0, 0), 1);
            g.DrawEllipse(pen, 2, 2, 12, 12);
        }
        var hIcon = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
        finally { DestroyIcon(hIcon); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _busyCts?.Cancel(); } catch { }
            _hotkey.Dispose();
            _rec.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _idleIcon.Dispose();
            _recIcon.Dispose();
            _busyIcon.Dispose();
            _lastSnipBitmap?.Dispose();
        }
        base.Dispose(disposing);
    }
}
