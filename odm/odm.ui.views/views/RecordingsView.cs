using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using odm.player;
using odm.ui.activities;
using odm.ui.controls;
using odm.ui.core;
using onvif.services;
using DateTime = System.DateTime;
using utils;

namespace odm.ui.views {

	/// <summary>
	/// A camera's Recording page: whether the ODM Recorder service records it (and how long its
	/// recordings are kept), where all recordings go, and its recordings played back - a day at a
	/// time on a timeline, with pause, skips, speed, a frame at a time, and export of a clip.
	/// </summary>
	public class RecordingsView : UserControl, IDisposable {
		readonly ChannelLinkEventArgs camera;
		readonly string cameraId;
		readonly CompositeDisposable disposables = new CompositeDisposable();
		string rtspUri;					//(the profile's stream, from the camera; null until it answers)

		// settings
		CheckBox recordBox;
		TextBox nameBox;
		ComboBox keepBox;
		TextBlock statusText;
		TextBlock serviceText;
		TextBox folderBox;
		TextBox nasUserBox;
		PasswordBox nasPasswordBox;
		ComboBox freeBox;
		ComboBox lengthBox;
		bool loading;

		// playback
		ComboBox dayBox;
		RecordingTimeline timeline;
		ContentControl playerHost;
		TextBlock emptyText;
		Button playButton;
		ComboBox speedBox;
		TextBlock timeText;
		TextBlock zoomText;
		TextBlock markText;
		Button exportButton;
		VideoPlayerView player;
		List<RecordingFile> files = new List<RecordingFile>();
		DateTime shownDay;
		long markStart = -1, markEnd = -1;
		bool paused;
		DispatcherTimer positionTimer, statusTimer;
		int statusTicks;

		static readonly int[] keepChoices = { 1, 3, 7, 14, 30, 60, 90, 180, 365, 0 };
		static readonly int[] freeChoices = { 5, 10, 15, 20, 25 };
		static readonly int[] lengthChoices = { 5, 10, 15, 30, 60 };
		static readonly int[] speeds = { 25, 50, 100, 200, 400, 800, 1600 };

		public RecordingsView(ChannelLinkEventArgs camera) {
			this.camera = camera;
			cameraId = Recorder.CameraId(camera.session.deviceUri, camera.token);
			Build();
			LoadSettings();
			LoadStreamUri();
			ShowStatus();
			LoadDays(null);

			statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
			statusTimer.Tick += (s, e) => {
				ShowStatus();
				FollowToday();
			};
			statusTimer.Start();
			positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
			positionTimer.Tick += (s, e) => ShowPosition();
			positionTimer.Start();
			disposables.Add(Disposable.Create(() => {
				statusTimer.Stop();
				positionTimer.Stop();
			}));
		}

		public void Dispose() {
			StopPlayer();
			disposables.Dispose();
		}

		//------------------------------------------------------------ layout

		static TextBlock Label(string text) {
			return new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
		}

		static Button SmallButton(string text, string tip) {
			return new Button { Content = text, ToolTip = tip, MinWidth = 34, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(2, 0, 2, 0) };
		}

		static ComboBox Choices<T>(IEnumerable<T> values, Func<T, string> text) {
			var box = new ComboBox { VerticalAlignment = VerticalAlignment.Center, MinWidth = 70 };
			foreach (var v in values) {
				box.Items.Add(new ComboBoxItem { Content = text(v), Tag = v });
			}
			return box;
		}

		static void Select<T>(ComboBox box, T value) {
			foreach (ComboBoxItem item in box.Items) {
				if (Equals(item.Tag, value)) {
					box.SelectedItem = item;
					return;
				}
			}
			box.SelectedIndex = 0;
		}

		static T Selected<T>(ComboBox box, T fallback) {
			var item = box.SelectedItem as ComboBoxItem;
			return item != null ? (T)item.Tag : fallback;
		}

		void Build() {
			var root = new DockPanel { LastChildFill = true };

			// --- this camera
			var top = new StackPanel { Margin = new Thickness(6) };
			DockPanel.SetDock(top, Dock.Top);
			var row = new WrapPanel();
			recordBox = new CheckBox { Content = "Record this camera", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, IsEnabled = false,
				ToolTip = "The ODM Recorder service records it around the clock, whether ODM is open or not" };
			recordBox.Checked += (s, e) => SaveCamera();
			recordBox.Unchecked += (s, e) => SaveCamera();
			row.Children.Add(recordBox);
			row.Children.Add(Label("Name:"));
			nameBox = new TextBox { MinWidth = 140, VerticalAlignment = VerticalAlignment.Center,
				ToolTip = "Shown in the recorder's log and files (the folder keeps the name it was first recorded under)" };
			nameBox.LostFocus += (s, e) => SaveCamera();
			row.Children.Add(nameBox);
			row.Children.Add(Label("Keep recordings:"));
			keepBox = Choices(keepChoices, d => d == 0 ? "until space runs low" : d == 1 ? "1 day" : d + " days");
			keepBox.SelectionChanged += (s, e) => SaveCamera();
			row.Children.Add(keepBox);
			statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
			row.Children.Add(statusText);
			top.Children.Add(row);
			serviceText = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
			top.Children.Add(serviceText);

			// --- where all recordings go
			var storage = new Grid { Margin = new Thickness(4) };
			for (int i = 0; i < 4; ++i) {
				storage.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
			}
			for (int i = 0; i < 4; ++i) {
				storage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			}
			Action<UIElement, int, int, int> place = (e, r, c, span) => {
				Grid.SetRow(e, r);
				Grid.SetColumn(e, c);
				Grid.SetColumnSpan(e, span);
				storage.Children.Add(e);
			};
			place(Label("Folder:"), 0, 0, 1);
			folderBox = new TextBox { Margin = new Thickness(0, 2, 0, 2), ToolTip = @"A local folder, or a share such as \\nas\video\ODM (a mapped drive letter is turned into its share)" };
			place(folderBox, 0, 1, 2);
			var browse = SmallButton("Browse...", "Choose the recordings folder");
			browse.Click += (s, e) => BrowseFolder();
			place(browse, 0, 3, 1);
			place(Label("NAS user:"), 1, 0, 1);
			var nas = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
			nasUserBox = new TextBox { MinWidth = 140, ToolTip = "Only for a share that needs a login (the service can't use yours)" };
			nas.Children.Add(nasUserBox);
			nas.Children.Add(Label("Password:"));
			nasPasswordBox = new PasswordBox { MinWidth = 120, ToolTip = "Left empty: the saved one is kept" };
			nas.Children.Add(nasPasswordBox);
			place(nas, 1, 1, 3);
			var limits = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
			limits.Children.Add(new TextBlock { Text = "Keep free:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
			freeBox = Choices(freeChoices, p => p + "% of the drive");
			freeBox.ToolTip = "When the drive gets fuller, the oldest recordings are deleted first";
			limits.Children.Add(freeBox);
			limits.Children.Add(Label("New file every:"));
			lengthBox = Choices(lengthChoices, m => m + " minutes");
			limits.Children.Add(lengthBox);
			place(limits, 2, 1, 3);
			var save = SmallButton("Save storage settings", "For all cameras; recordings already made stay where they are");
			save.HorizontalAlignment = HorizontalAlignment.Left;
			save.Margin = new Thickness(0, 4, 0, 0);
			save.Click += (s, e) => SaveStorage();
			place(save, 3, 1, 1);
			var expander = new Expander { Header = "Recordings storage (all cameras)", Content = storage, Margin = new Thickness(0, 4, 0, 0) };
			top.Children.Add(expander);
			root.Children.Add(top);

			// --- playback controls (bottom)
			var bottom = new StackPanel { Margin = new Thickness(6) };
			DockPanel.SetDock(bottom, Dock.Bottom);
			var dayRow = new DockPanel { LastChildFill = true };
			var dayLabel = new TextBlock { Text = "Day:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
			DockPanel.SetDock(dayLabel, Dock.Left);
			dayRow.Children.Add(dayLabel);
			dayBox = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Top };
			dayBox.SelectionChanged += (s, e) => {
				if (!loading && dayBox.SelectedItem is ComboBoxItem) {
					ShowDay((DateTime)((ComboBoxItem)dayBox.SelectedItem).Tag, -1);
				}
			};
			DockPanel.SetDock(dayBox, Dock.Left);
			dayRow.Children.Add(dayBox);
			var refresh = SmallButton("\u21BB", "Look for new recordings");
			refresh.VerticalAlignment = VerticalAlignment.Top;
			refresh.Click += (s, e) => LoadDays(shownDay);
			DockPanel.SetDock(refresh, Dock.Left);
			dayRow.Children.Add(refresh);
			timeline = new RecordingTimeline { Margin = new Thickness(8, 0, 0, 0) };
			timeline.Seek += m => SeekTo(m);
			timeline.ZoomChanged += () => zoomText.Text = timeline.ZoomName;
			dayRow.Children.Add(timeline);
			bottom.Children.Add(dayRow);

			var controls = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
			var back = SmallButton("\u23EA 10 s", "Back 10 seconds");
			back.Click += (s, e) => SeekBy(-10000);
			controls.Children.Add(back);
			playButton = SmallButton("\u275A\u275A Pause", "Pause or play");
			playButton.MinWidth = 80;
			playButton.Click += (s, e) => SetPaused(!paused);
			controls.Children.Add(playButton);
			var forward = SmallButton("10 s \u23E9", "Forward 10 seconds");
			forward.Click += (s, e) => SeekBy(10000);
			controls.Children.Add(forward);
			var step = SmallButton("Next frame", "Pauses, then shows one frame at a time");
			step.Click += (s, e) => StepFrame();
			controls.Children.Add(step);
			controls.Children.Add(Label("Speed:"));
			speedBox = Choices(speeds, p => p == 25 ? "\u00BC\u00D7" : p == 50 ? "\u00BD\u00D7" : (p / 100) + "\u00D7");
			speedBox.ToolTip = "Sound plays only at 1\u00D7";
			Select(speedBox, 100);
			speedBox.SelectionChanged += (s, e) => WithBuffer(md => md.playbackSpeed = Selected(speedBox, 100));
			controls.Children.Add(speedBox);
			timeText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0), FontWeight = FontWeights.SemiBold, MinWidth = 150 };
			controls.Children.Add(timeText);
			var zoomOut = SmallButton("\u2212", "Show more of the day");
			zoomOut.Click += (s, e) => { timeline.ZoomOut(); zoomText.Text = timeline.ZoomName; };
			controls.Children.Add(zoomOut);
			zoomText = new TextBlock { Text = timeline.ZoomName, VerticalAlignment = VerticalAlignment.Center, MinWidth = 44, TextAlignment = TextAlignment.Center };
			controls.Children.Add(zoomText);
			var zoomIn = SmallButton("+", "Zoom in around the position");
			zoomIn.Click += (s, e) => { timeline.ZoomIn(); zoomText.Text = timeline.ZoomName; };
			controls.Children.Add(zoomIn);
			var markIn = SmallButton("Mark start", "The clip to export starts here");
			markIn.Margin = new Thickness(16, 0, 2, 0);
			markIn.Click += (s, e) => SetMark(true);
			controls.Children.Add(markIn);
			var markOut = SmallButton("Mark end", "The clip to export ends here");
			markOut.Click += (s, e) => SetMark(false);
			controls.Children.Add(markOut);
			exportButton = SmallButton("Export...", "Save the marked clip as one MKV file (copied, not re-encoded)");
			exportButton.IsEnabled = false;
			exportButton.Click += (s, e) => Export();
			controls.Children.Add(exportButton);
			markText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Foreground = Brushes.Gray };
			controls.Children.Add(markText);
			var openFolder = SmallButton("Open folder", "This camera's recordings in Explorer");
			openFolder.Margin = new Thickness(16, 0, 2, 0);
			openFolder.Click += (s, e) => OpenFolder();
			controls.Children.Add(openFolder);
			bottom.Children.Add(controls);
			root.Children.Add(bottom);

			// --- the picture
			var picture = new Grid { Background = Brushes.Black, MinHeight = 160 };
			playerHost = new ContentControl();
			picture.Children.Add(playerHost);
			emptyText = new TextBlock { Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
				TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20) };
			picture.Children.Add(emptyText);
			root.Children.Add(picture);

			Content = root;
		}

		//------------------------------------------------------------ settings

		IniFile ReadSettings() {
			try {
				return IniFile.Read(Recorder.SettingsPath);
			} catch (Exception err) {
				dbg.Error(err);
				return new IniFile();
			}
		}

		string Section { get { return "camera:" + cameraId; } }

		string DefaultName() {
			var host = camera.session.deviceUri.Host;
			return String.IsNullOrEmpty(camera.token) ? host : host + " " + camera.token;
		}

		void LoadSettings() {
			loading = true;
			try {
				var ini = ReadSettings();
				var exists = ini.Section(Section, false) != null;
				recordBox.IsChecked = exists && ini.GetInt(Section, "enabled", 0) != 0;
				nameBox.Text = exists ? ini.Get(Section, "name", DefaultName()) : DefaultName();
				Select(keepBox, ini.GetInt(Section, "keepDays", 14));
				folderBox.Text = ini.Get("settings", "folder", @"C:\ODM Recordings");
				nasUserBox.Text = ini.Get("settings", "nasUser", "");
				Select(freeBox, ini.GetInt("settings", "minFreePercent", 10));
				Select(lengthBox, ini.GetInt("settings", "segmentMinutes", 15));
			} finally {
				loading = false;
			}
		}

		void LoadStreamUri() {
			if (camera.profile == null) {
				statusText.Text = "This profile has no video stream to record.";
				return;
			}
			var setup = new StreamSetup {
				stream = StreamType.rtpUnicast,
				transport = new Transport { protocol = TransportProtocol.rtsp }
			};
			disposables.Add(camera.session.GetStreamUri(setup, camera.profile.token)
				.ObserveOnCurrentDispatcher()
				.Subscribe(uri => {
					rtspUri = uri.uri;
					recordBox.IsEnabled = true;
					RefreshCameraAddress();
				}, err => {
					dbg.Error(err);
					statusText.Text = "The camera didn't give its stream address: " + err.Message;
				}));
		}

		/// <summary>a camera already recorded: its stream address and login brought up to date (they
		/// change when the camera gets another address or the login changes)</summary>
		void RefreshCameraAddress() {
			var ini = ReadSettings();
			if (ini.Section(Section, false) == null || ini.GetInt(Section, "enabled", 0) == 0) {
				return;
			}
			var account = AccountManager.Instance.CurrentAccount;
			var user = account.IsAnonymous ? "" : account.Name;
			var password = account.IsAnonymous ? "" : account.Password;
			if (ini.Get(Section, "rtsp") == rtspUri && ini.Get(Section, "user") == user && SamePassword(ini.Get(Section, "password"), password)) {
				return;
			}
			SaveCamera();
		}

		static bool SamePassword(string sealedText, string password) {
			try {
				if (String.IsNullOrEmpty(sealedText)) {
					return String.IsNullOrEmpty(password);
				}
				var bytes = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(sealedText),
					Encoding.ASCII.GetBytes("ODM Recorder"), System.Security.Cryptography.DataProtectionScope.LocalMachine);
				return Encoding.UTF8.GetString(bytes) == password;
			} catch {
				return false;
			}
		}

		void SaveCamera() {
			if (loading) {
				return;
			}
			try {
				var ini = ReadSettings();
				var enabled = recordBox.IsChecked == true;
				var exists = ini.Section(Section, false) != null;
				if (!exists && !enabled) {
					return;			//(nothing to keep for a camera never recorded)
				}
				var name = String.IsNullOrWhiteSpace(nameBox.Text) ? DefaultName() : nameBox.Text.Trim();
				ini.Set(Section, "name", name);
				if (String.IsNullOrEmpty(ini.Get(Section, "folder"))) {
					ini.Set(Section, "folder", UniqueFolder(ini, Recorder.FolderName(name)));
				}
				if (rtspUri != null) {
					var account = AccountManager.Instance.CurrentAccount;
					var user = account.IsAnonymous ? "" : account.Name;
					var password = account.IsAnonymous ? "" : account.Password;
					ini.Set(Section, "rtsp", rtspUri);
					ini.Set(Section, "transport", "tcp");
					ini.Set(Section, "user", user);
					if (!SamePassword(ini.Get(Section, "password"), password)) {
						ini.Set(Section, "password", Recorder.Protect(password));
					}
				}
				ini.Set(Section, "enabled", enabled ? "1" : "0");
				ini.Set(Section, "keepDays", Selected(keepBox, 14).ToString(CultureInfo.InvariantCulture));
				if (ini.Section("settings", false) == null) {
					ini.Set("settings", "folder", folderBox.Text);
				}
				MoveSettingsFirst(ini);
				ini.Write(Recorder.SettingsPath);
				if (enabled) {
					Recorder.StartService();
				}
				ShowStatus();
			} catch (Exception err) {
				dbg.Error(err);
				MessageBox.Show(Window.GetWindow(this), "Can't save the recording settings: " + err.Message, "ODM Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);
			}
		}

		/// <summary>a folder name no other camera uses</summary>
		static string UniqueFolder(IniFile ini, string folder) {
			var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var s in ini.sections) {
				if (s.Key.StartsWith("camera:", StringComparison.OrdinalIgnoreCase)) {
					used.Add(ini.Get(s.Key, "folder"));
				}
			}
			var candidate = folder;
			for (int n = 2; used.Contains(candidate); ++n) {
				candidate = folder + " (" + n + ")";
			}
			return candidate;
		}

		static void MoveSettingsFirst(IniFile ini) {
			var index = ini.sections.FindIndex(s => String.Equals(s.Key, "settings", StringComparison.OrdinalIgnoreCase));
			if (index > 0) {
				var s = ini.sections[index];
				ini.sections.RemoveAt(index);
				ini.sections.Insert(0, s);
			}
		}

		void BrowseFolder() {
			using (var dialog = new System.Windows.Forms.FolderBrowserDialog()) {
				dialog.Description = "Where the ODM Recorder service saves recordings";
				dialog.SelectedPath = folderBox.Text;
				if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) {
					folderBox.Text = Recorder.UncPath(dialog.SelectedPath);
				}
			}
		}

		void SaveStorage() {
			try {
				var folder = Recorder.UncPath(folderBox.Text.Trim());
				if (String.IsNullOrEmpty(folder) || (!folder.StartsWith(@"\\") && !(folder.Length >= 3 && folder[1] == ':' && folder[2] == '\\'))) {
					MessageBox.Show(Window.GetWindow(this), @"The recordings folder needs a full path, such as D:\ODM Recordings or \\nas\video\ODM.",
						"ODM Recorder", MessageBoxButton.OK, MessageBoxImage.Information);
					return;
				}
				folderBox.Text = folder;
				var ini = ReadSettings();
				ini.Set("settings", "folder", folder);
				ini.Set("settings", "nasUser", nasUserBox.Text.Trim());
				if (nasPasswordBox.Password.Length > 0) {
					ini.Set("settings", "nasPassword", Recorder.Protect(nasPasswordBox.Password));
					nasPasswordBox.Clear();
				} else if (nasUserBox.Text.Trim().Length == 0) {
					ini.Set("settings", "nasPassword", "");
				}
				ini.Set("settings", "minFreePercent", Selected(freeBox, 10).ToString(CultureInfo.InvariantCulture));
				ini.Set("settings", "segmentMinutes", Selected(lengthBox, 15).ToString(CultureInfo.InvariantCulture));
				MoveSettingsFirst(ini);
				ini.Write(Recorder.SettingsPath);
				ShowStatus();
				LoadDays(null);
			} catch (Exception err) {
				dbg.Error(err);
				MessageBox.Show(Window.GetWindow(this), "Can't save the storage settings: " + err.Message, "ODM Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);
			}
		}

		//------------------------------------------------------------ status

		void ShowStatus() {
			try {
				if (statusTicks++ % 5 == 0) {
					var problem = Recorder.ServiceProblem();
					serviceText.Text = problem;
					serviceText.Visibility = problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
				}
				var status = File.Exists(Recorder.StatusPath) ? IniFile.Read(Recorder.StatusPath) : new IniFile();
				string text;
				Brush color = Brushes.Gray;
				var state = status.Get(Section, "state", "");
				long updated;
				Int64.TryParse(status.Get("service", "updated", "0"), out updated);
				var fresh = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - updated < 20;
				if (recordBox.IsChecked != true) {
					text = "Not recorded";
				} else if (!fresh) {
					text = "Waiting for the recorder service";
					color = Brushes.DarkOrange;
				} else if (state == "recording") {
					long since;
					Int64.TryParse(status.Get(Section, "since", "0"), out since);
					text = "\u25CF Recording" + (since > 0 ? " since " + DateTimeOffset.FromUnixTimeSeconds(since).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "");
					color = Brushes.Firebrick;
				} else if (state.Length == 0) {
					text = "Starting";
				} else {
					var error = status.Get(Section, "error", "");
					text = Char.ToUpper(state[0]) + state.Substring(1) + (error.Length > 0 ? ": " + error : "");
					color = Brushes.DarkOrange;
				}
				if (status.Get("service", "storage", "ok") != "ok" && recordBox.IsChecked == true) {
					text += "  (storage: " + status.Get("service", "storageProblem", "unavailable") + ")";
					color = Brushes.DarkOrange;
				}
				statusText.Text = text;
				statusText.Foreground = color;
			} catch (Exception err) {
				dbg.Error(err);
			}
		}

		//------------------------------------------------------------ recordings

		string CameraFolder() {
			var ini = ReadSettings();
			var folder = ini.Get(Section, "folder", "");
			if (folder.Length == 0) {
				return null;
			}
			return Path.Combine(ini.Get("settings", "folder", @"C:\ODM Recordings"), Recorder.FolderName(folder));
		}

		int SegmentMinutes() {
			return ReadSettings().GetInt("settings", "segmentMinutes", 15);
		}

		/// <summary>the days with recordings; shows the given day (or the newest)</summary>
		void LoadDays(DateTime? keep) {
			var folder = CameraFolder();
			List<DateTime> days;
			try {
				days = folder != null ? RecordingIndex.Days(folder) : new List<DateTime>();
			} catch (Exception err) {
				dbg.Error(err);
				days = new List<DateTime>();
			}
			loading = true;
			try {
				dayBox.Items.Clear();
				foreach (var d in days) {
					dayBox.Items.Add(new ComboBoxItem { Content = d.ToString("D", CultureInfo.CurrentCulture), Tag = d });
				}
			} finally {
				loading = false;
			}
			if (days.Count == 0) {
				StopPlayer();
				files.Clear();
				timeline.SetDay(0, 0, new KeyValuePair<long, long>[0]);
				emptyText.Text = recordBox.IsChecked == true ? "No recordings yet: they appear here a few seconds after recording starts (\u21BB to look again)."
					: "No recordings of this camera. Tick \"Record this camera\" to start.";
				emptyText.Visibility = Visibility.Visible;
				return;
			}
			var show = keep.HasValue && days.Contains(keep.Value) ? keep.Value : days[0];
			var resume = keep.HasValue && keep.Value == show ? timeline.Position : -1;
			loading = true;
			Select(dayBox, show);
			loading = false;
			ShowDay(show, resume);
		}

		void ShowDay(DateTime day, long startAt) {
			var folder = CameraFolder();
			if (folder == null) {
				return;
			}
			shownDay = day;
			files = RecordingIndex.Files(folder, day, SegmentMinutes());
			var dayStart = new DateTimeOffset(day.Date, TimeZoneInfo.Local.GetUtcOffset(day.Date)).ToUnixTimeMilliseconds();
			var dayEnd = new DateTimeOffset(day.Date.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(day.Date.AddDays(1))).ToUnixTimeMilliseconds();
			timeline.SetDay(dayStart, dayEnd, files.Select(f => new KeyValuePair<long, long>(f.StartMs, f.EndMs)));
			markStart = markEnd = -1;
			ShowMarks();
			StopPlayer();
			if (files.Count == 0) {
				emptyText.Text = "No recordings on this day.";
				emptyText.Visibility = Visibility.Visible;
				return;
			}
			emptyText.Visibility = Visibility.Collapsed;
			// today: from a minute before the latest; another day: from its first recording
			long target = startAt;
			if (target < 0) {
				target = day.Date == DateTime.Today ? Math.Max(files.Last().StartMs, files.Last().EndMs - 60000) : files[0].StartMs;
			}
			try {
				StartPlayer(target);
			} catch (Exception err) {
				dbg.Error(err);
				StopPlayer();
				emptyText.Text = "Can't play the recordings: " + err.Message;
				emptyText.Visibility = Visibility.Visible;
			}
		}

		/// <summary>today's recordings as they are made: the timeline kept up to date, and playback that
		/// reached the end of the last file carried on into the next one when the recorder starts it</summary>
		void FollowToday() {
			try {
				if (shownDay != DateTime.Today || recordBox.IsChecked != true) {
					return;
				}
				var folder = CameraFolder();
				if (folder == null) {
					return;
				}
				var fresh = RecordingIndex.Files(folder, shownDay, SegmentMinutes());
				if (fresh.Count == 0) {
					return;
				}
				if (files.Count == 0) {
					LoadDays(shownDay);		//(the first recording of the day)
					return;
				}
				int ended = -1;
				WithBuffer(md => ended = md.playbackState);
				var newer = fresh.Last().StartMs > playerLastStart;
				files = fresh;
				var dayStart = new DateTimeOffset(shownDay.Date, TimeZoneInfo.Local.GetUtcOffset(shownDay.Date)).ToUnixTimeMilliseconds();
				var dayEnd = new DateTimeOffset(shownDay.Date.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(shownDay.Date.AddDays(1))).ToUnixTimeMilliseconds();
				timeline.SetDay(dayStart, dayEnd, files.Select(f => new KeyValuePair<long, long>(f.StartMs, f.EndMs)));
				// (ended: a newer file to go on into, or the file being written couldn't be read yet - it had
				// just been started - and is worth another try)
				long size = 0;
				try { size = new FileInfo(files.Last().path).Length; } catch (IOException) { }
				var growing = size != lastSize;
				lastSize = size;
				var retry = !newer && !files.Last().finished && growing && DateTime.UtcNow - lastRestart > TimeSpan.FromSeconds(5);
				if (ended == 3 && (newer || retry) && player != null) {
					lastRestart = DateTime.UtcNow;
					var at = timeline.Position;
					var wasPaused = paused;
					StopPlayer();
					StartPlayer(at + 1);
					if (wasPaused) {
						SetPaused(true);
					}
				}
			} catch (Exception err) {
				dbg.Error(err);
			}
		}

		void StartPlayer(long target) {
			var resolution = camera.profile != null && camera.profile.videoEncoderConfiguration != null
				? camera.profile.videoEncoderConfiguration.resolution : new VideoResolution { width = 1280, height = 720 };
			var model = new VideoPlayerView.Model(
				new StreamSetup { stream = StreamType.rtpUnicast, transport = new Transport { protocol = TransportProtocol.rtsp } },
				new MediaUri { uri = RecordingIndex.PlayerUrl(files) },
				resolution, false, null);
			playerLastStart = files.Count > 0 ? files.Last().StartMs : -1;
			player = new VideoPlayerView(model, null);
			playerHost.Content = player;
			paused = false;
			ShowPaused();
			timeline.Position = target;
			// (the player opens the shared header a moment after starting: the first commands wait for it)
			pendingSeek = target;
		}

		long pendingSeek = -1;
		DateTime lastRestart = DateTime.MinValue;
		long lastSize = -1;			//(the size of the file being written, at the last look)
		long playerLastStart = -1;		//(the start of the last recording the player was given)

		void StopPlayer() {
			if (player != null) {
				try {
					player.Dispose();
				} catch (Exception err) {
					dbg.Error(err);
				}
				playerHost.Content = null;
				player = null;
			}
		}

		void WithBuffer(Action<MappedData> action) {
			if (player == null) {
				return;
			}
			using (var md = player.LockVideoBuffer()) {
				if (md != null) {
					action(md.value);
				}
			}
		}

		void SeekTo(long moment) {
			if (player == null) {
				return;
			}
			timeline.Position = moment;
			WithBuffer(md => md.PlaybackSeek(moment));
		}

		void SeekBy(long ms) {
			SeekTo(Math.Max(0, timeline.Position + ms));
		}

		void SetPaused(bool value) {
			paused = value;
			WithBuffer(md => md.playbackPaused = value);
			ShowPaused();
		}

		void StepFrame() {
			if (!paused) {
				SetPaused(true);
			}
			WithBuffer(md => md.PlaybackStep());
		}

		void ShowPaused() {
			playButton.Content = paused ? "\u25B6 Play" : "\u275A\u275A Pause";
		}

		void ShowPosition() {
			if (player == null) {
				timeText.Text = "";
				return;
			}
			WithBuffer(md => {
				if (pendingSeek >= 0) {
					md.playbackSpeed = Selected(speedBox, 100);
					md.playbackPaused = paused;
					md.PlaybackSeek(pendingSeek);
					pendingSeek = -1;
					return;
				}
				var state = md.playbackState;
				var position = md.playbackPosition;
				if (position > 0 && !timeline.IsMouseCaptured) {
					timeline.Position = position;
				}
				string when = position > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(position).ToLocalTime().ToString("T", CultureInfo.CurrentCulture) : "";
				timeText.Text = state == 3 ? when + "  (end)" : state == 4 ? "can't play the recordings" : when;
			});
			if (markStart >= 0 && markEnd < 0) {
				timeline.SetMarks(markStart, -1);
			}
		}

		//------------------------------------------------------------ export

		void SetMark(bool start) {
			var at = timeline.Position;
			if (at <= 0) {
				return;
			}
			if (start) {
				markStart = at;
				if (markEnd >= 0 && markEnd <= markStart) {
					markEnd = -1;
				}
			} else {
				markEnd = at;
				if (markStart < 0 || markStart >= markEnd) {
					markStart = Math.Max(0, markEnd - 60000);
				}
			}
			ShowMarks();
		}

		void ShowMarks() {
			timeline.SetMarks(markStart, markEnd);
			Func<long, string> time = m => DateTimeOffset.FromUnixTimeMilliseconds(m).ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
			if (markStart >= 0 && markEnd > markStart) {
				markText.Text = time(markStart) + " \u2013 " + time(markEnd) + "  (" + TimeSpan.FromMilliseconds(markEnd - markStart).ToString(@"h\:mm\:ss") + ")";
			} else if (markStart >= 0) {
				markText.Text = "from " + time(markStart);
			} else {
				markText.Text = "";
			}
			exportButton.IsEnabled = markStart >= 0 && markEnd > markStart;
		}

		void Export() {
			var chosen = files.Where(f => f.EndMs > markStart && f.StartMs < markEnd).ToList();
			if (chosen.Count == 0) {
				MessageBox.Show(Window.GetWindow(this), "There are no recordings between the marks.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}
			var start = DateTimeOffset.FromUnixTimeMilliseconds(markStart).ToLocalTime();
			var dialog = new Microsoft.Win32.SaveFileDialog {
				Title = "Export the clip",
				Filter = "Matroska video (*.mkv)|*.mkv",
				FileName = Recorder.FolderName(nameBox.Text) + " " + start.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) + ".mkv",
				InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
			};
			if (dialog.ShowDialog(Window.GetWindow(this)) != true) {
				return;
			}
			var args = new StringBuilder("--export ");
			Func<string, string> quote = a => "\"" + a.Replace("\"", "") + "\"";
			args.Append(quote(dialog.FileName)).Append(' ').Append(markStart).Append(' ').Append(markEnd);
			foreach (var f in chosen) {
				args.Append(' ').Append(f.StartMs).Append(' ').Append(quote(f.path));
			}
			exportButton.IsEnabled = false;
			markText.Text = "Exporting...";
			var target = dialog.FileName;
			var started = new ProcessStartInfo(Recorder.ProgramPath, args.ToString()) {
				UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
			};
			var dispatcher = Dispatcher;
			System.Threading.Tasks.Task.Factory.StartNew(() => {
				string error = null;
				try {
					using (var process = Process.Start(started)) {
						var stderr = process.StandardError.ReadToEnd();
						process.WaitForExit();
						if (process.ExitCode != 0) {
							error = stderr.Trim().Length > 0 ? stderr.Trim() : "exit code " + process.ExitCode;
						}
					}
				} catch (Exception err) {
					error = err.Message;
				}
				dispatcher.BeginInvoke(new Action(() => {
					ShowMarks();
					if (error != null) {
						MessageBox.Show(Window.GetWindow(this), "The export failed: " + error, "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
					} else {
						markText.Text = "Saved " + Path.GetFileName(target);
					}
				}));
			});
		}

		void OpenFolder() {
			var folder = CameraFolder();
			if (folder == null || !Directory.Exists(folder)) {
				folder = ReadSettings().Get("settings", "folder", @"C:\ODM Recordings");
			}
			try {
				if (Directory.Exists(folder)) {
					Process.Start("explorer.exe", "\"" + folder + "\"");
				}
			} catch (Exception err) {
				dbg.Error(err);
			}
		}
	}
}
