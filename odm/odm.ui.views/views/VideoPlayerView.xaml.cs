using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.FSharp.Control;
using Microsoft.Practices.Unity;
using odm.infra;
using odm.player;
using odm.ui.core;
using onvif.services;
using utils;
using Unit = Microsoft.FSharp.Core.Unit;

namespace odm.ui.activities {
	/// <summary>
	/// Interaction logic for VideoPlayer.xaml
	/// </summary>
	public partial class VideoPlayerView : UserControl, IDisposable, IPlaybackController, INotifyPropertyChanged {

		#region Activity definition
		public static FSharpAsync<Result> Show(IUnityContainer container, Model model) {
			return container.StartViewActivity<Result>(context => {
				var view = new VideoPlayerView(model, context);

				var presenter = container.Resolve<IViewPresenter>();
				presenter.ShowView(view);
			});
		}
		#endregion

		public VideoPlayerView() {

		}

		private CompositeDisposable disposables = new CompositeDisposable();
		private SerialDisposable renderSubscription = new SerialDisposable();
		bool _isPaused = false;
		public bool isPaused {
			get {
				return _isPaused;
			}
			set {
				_isPaused = value;
				NotifyPropertyChanged("isPaused");
			}
		}
		IPlaybackSession playbackSession;
		public LocalVideoPlayer Strings { get { return LocalVideoPlayer.instance; } }

		/// <summary>what the player says it is decoding, e.g. "H.265  2560x1440" (empty until the first frame)</summary>
		public string StreamInfo { get { return streamInfo.Text ?? ""; } }
		public void Init(Model model) {
			OnCompleted += () => {
				try {
					disposables.Dispose();
				} catch (Exception err) {
					dbg.Error(err);
				}
			};

			VerifyAccess();
			disposables.Add(renderSubscription);
			isPaused = false;
			InitializeComponent();

			Unloaded += (s, e) => WatchOwnerKeys(null);
			disposables.Add(Disposable.Create(() => WatchOwnerKeys(null)));	//(disposed while still loaded)
			disposables.Add(Disposable.Create(CloseFullScreen));

			captionNoSignal.CreateBinding(TextBlock.TextProperty, Strings, s => s.noSignal);
			noSignalPanel.Visibility = System.Windows.Visibility.Hidden;

			btnPause.Click += new RoutedEventHandler(btnPause_Click);
			btnResume.Click += new RoutedEventHandler(btnPause_Click);

			InitAudio();

			btnPause.CreateBinding(Button.VisibilityProperty, this, x => { return x.isPaused ? Visibility.Collapsed : Visibility.Visible; });
			btnResume.CreateBinding(Button.VisibilityProperty, this, x => { return !x.isPaused ? Visibility.Collapsed : Visibility.Visible; });

			playbackStatistics.Visibility = AppDefaults.visualSettings.ShowVideoPlaybackStatistics ? Visibility.Visible : Visibility.Collapsed;

			if (model.isUriEnabled) {
				uriString.Visibility = System.Windows.Visibility.Visible;
				uriString.Text = model.mediaUri.uri;
			} else {
				uriString.Visibility = System.Windows.Visibility.Collapsed;
			}
			VideoStartup(model);
		}

		void btnPause_Click(object sender, RoutedEventArgs e) {
			if (isPaused) {
				Resume();
			} else {
				Pause();
			}
		}

		IPlayer player;
		VideoBuffer videoBuff;

		/// <summary>playing recordings (an "odmplay:" url) rather than a camera</summary>
		bool recordingsMode;

		/// <summary>the shared header, for the Recordings view's controls (null before the player starts)</summary>
		public IDisposable<MappedData> LockVideoBuffer() {
			return videoBuff != null ? videoBuff.Lock() : null;
		}

		void VideoStartup(Model model) {
			recordingsMode = model.mediaUri.uri != null && model.mediaUri.uri.StartsWith("odmplay:");
			player = new HostedPlayer();
			var res = model.encoderResolution;
			videoBuff = new VideoBuffer(res.width, res.height);
			player.SetVideoBuffer(videoBuff);

			var account = AccountManager.Instance.CurrentAccount;
			UserNameToken utoken = null;
			if (!account.IsAnonymous) {
				utoken = new UserNameToken(account.Name, account.Password);
			}

			if (model.metadataReceiver != null) {
				player.SetMetadataReciever(model.metadataReceiver);
			}

			MediaStreamInfo.Transport transp;
			switch (model.streamSetup.transport.protocol) {
				case TransportProtocol.http:
					transp = MediaStreamInfo.Transport.Http;
					break;
				case TransportProtocol.rtsp:
					transp = MediaStreamInfo.Transport.Tcp;
					break;
				default:
					transp = MediaStreamInfo.Transport.Udp;
					break;
			}
			MediaStreamInfo mstrInfo = new MediaStreamInfo(model.mediaUri.uri, transp, utoken);
			if (recordingsMode) {
				//(recordings: their own controls; nothing to talk to, and no signal while paused is normal)
				var pauseButtons = btnPause.Parent as FrameworkElement;
				if (pauseButtons != null) {
					pauseButtons.Visibility = Visibility.Collapsed;
				}
			} else {
				InitTalk(model.mediaUri.uri, account.IsAnonymous ? "" : account.Name, account.IsAnonymous ? "" : account.Password);
			}
			disposables.Add(player.Play(mstrInfo, this));
			InitPlayback(videoBuff);
		}
		public void Dispose() {
			try {
				Cancel();
			} catch (Exception err) {
				dbg.Error(err);
			}
		}

		public void Shutdown() {

		}

		public new bool Initialized(IPlaybackSession playbackSession) {
			this.playbackSession = playbackSession;
			return true;
		}

		public void Pause() {
			VerifyAccess();
			isPaused = true;
		}
		public void Resume() {
			VerifyAccess();
			isPaused = false;
		}

		private class PlaybackStatistics {
			private PlaybackStatistics() {
				signal = 0;
				noSignalProcessor = NoSignalProcessor().GetEnumerator();
				UpdateNoSignal();
			}
			static public PlaybackStatistics Start() {
				return new PlaybackStatistics();
			}

			public const long noSignalDelay = 300;
			public const long noSignalTimeout = 2000;
			public const long noSignalTimeoutInitial = 5000;

			public bool isNoSignal { get; private set; }
			public byte signal { get; private set; }
			public double avgRenderingFps { get; private set; }
			public double avgDecodingFps { get; private set; }

			CircularBuffer<long> renderTimes = new CircularBuffer<long>(128);
			CircularBuffer<long> decodeTimes = new CircularBuffer<long>(128);
			IEnumerator<bool> noSignalProcessor;

			private static double SecondsFromTicks(long ticks) {
				return (double)ticks / (double)Stopwatch.Frequency;
			}

			private static double CalculateAvgFpsFromTimes(CircularBuffer<long> times) {
				if (times.length < 2) {
					return 0;
				}
				return times.length / SecondsFromTicks(times.last - times.first);
			}

			private void UpdateNoSignal() {
				noSignalProcessor.MoveNext();
				isNoSignal = noSignalProcessor.Current;
			}

			/// <summary>state machine for no signal</summary>
			/// <returns>true if no signal detected</returns>
			private IEnumerable<bool> NoSignalProcessor() {
				var isNoSignal = false;
				var timer = Stopwatch.StartNew();

				while (signal == 0) {
					if (timer.ElapsedMilliseconds > noSignalTimeoutInitial) {
						isNoSignal = true;
						timer.Restart();
						break;
					}
					yield return isNoSignal;
				}

				while (true) {
					if (signal != 0) {
						decodeTimes.Enqueue(Stopwatch.GetTimestamp());
						if (!isNoSignal) {
							timer.Restart();
						} else if (timer.ElapsedMilliseconds > noSignalDelay) {
							isNoSignal = false;
							timer.Restart();
						}
					} else if (!isNoSignal && timer.ElapsedMilliseconds > noSignalTimeout) {
						isNoSignal = true;
						timer.Restart();
					}
					yield return isNoSignal;
				}
			}

			public void Update(VideoBuffer videoBuffer) {
				//update rendering times history
				renderTimes.Enqueue(Stopwatch.GetTimestamp());

				//evaluate averange rendering fps
				avgRenderingFps = CalculateAvgFpsFromTimes(renderTimes);

				//update no signal indicator
				using (var md = videoBuffer.Lock()) {
					signal = md.value.signal;
					md.value.signal = 0;
				}
				UpdateNoSignal();

				//evaluate averange rendering fps
				avgDecodingFps = CalculateAvgFpsFromTimes(decodeTimes);
			}
		}
		/// <summary>
		/// Initiate rendering loop
		/// </summary>
		/// <param name="videoBuffer"></param>
		public void InitPlayback(VideoBuffer videoBuffer) {
			if (videoBuffer == null) {
				throw new ArgumentNullException("videoBufferDescription");
			}
			VerifyAccess();

			TimeSpan renderinterval;
			try {
				int fps = AppDefaults.visualSettings.ui_video_rendering_fps;
				fps = (fps <= 0 || fps > 100) ? 100 : fps;
				renderinterval = TimeSpan.FromMilliseconds(1000 / fps);
			} catch {
				renderinterval = TimeSpan.FromMilliseconds(1000 / 30);
			}

			var cancellationTokenSource = new CancellationTokenSource();
			renderSubscription.Disposable = Disposable.Create(() => {
				cancellationTokenSource.Cancel();
			});
			var bitmap = PrepareForRendering(videoBuffer);
			var cancellationToken = cancellationTokenSource.Token;
			var dispatcher = this.Dispatcher; //Application.Current.Dispatcher;
			var renderingTask = Task.Factory.StartNew(() => {
				var statistics = PlaybackStatistics.Start();
				using (videoBuffer.Lock()) {
					try {
						//start rendering loop
						while (!cancellationToken.IsCancellationRequested) {
							using (var processingEvent = new ManualResetEventSlim(false)) {
								dispatcher.BeginInvoke(() => {
									using (Disposable.Create(() => processingEvent.Set())) {
										if (!cancellationToken.IsCancellationRequested) {
											//update statisitc info
											statistics.Update(videoBuffer);

											//the audio controls, to the player and back
											UpdateAudio(videoBuffer);

											//render farme to screen
											DrawFrame(bitmap, videoBuffer, statistics);
										}
									}
								});
								processingEvent.Wait(cancellationToken);
							}
							cancellationToken.WaitHandle.WaitOne(renderinterval);
						}
					} catch (OperationCanceledException) {
						//swallow exception
					} catch (Exception error) {
						dbg.Error(error);
					}
				}
			}, cancellationToken);

		}

		private WriteableBitmap PrepareForRendering(VideoBuffer videoBuffer) {
			PixelFormat pixelFormat;
			if (videoBuffer.pixelFormat == PixFrmt.rgb24) {
				pixelFormat = PixelFormats.Rgb24;
			} else if (videoBuffer.pixelFormat == PixFrmt.bgra32) {
				pixelFormat = PixelFormats.Bgra32;
			} else if (videoBuffer.pixelFormat == PixFrmt.bgr24) {
				pixelFormat = PixelFormats.Bgr24;
			} else {
				throw new Exception("unsupported pixel format");
			}
			var bitmap = new WriteableBitmap(
				videoBuffer.width, videoBuffer.height,
				96, 96,
				pixelFormat, null
			);
			_imgVIew.Source = bitmap;
			return bitmap;
		}

		private void DrawFrame(WriteableBitmap bitmap, VideoBuffer videoBuffer, PlaybackStatistics statistics) {
			VerifyAccess();
			if (isPaused) {
				return;
			}
			using (var md = videoBuffer.Lock()) {
				// internally calls lock\unlock, uses MILUtilities.MILCopyPixelBuffer
				bitmap.WritePixels(
					new Int32Rect(0, 0, videoBuffer.width, videoBuffer.height),
					md.value.scan0Ptr, videoBuffer.size, videoBuffer.stride,
					0, 0
				);
			}
			//what is playing (from the player), top right
			string info;
			using (var md = videoBuffer.Lock()) {
				info = md.value.info;
			}
			if (streamInfo.Text != info) {
				streamInfo.Text = info;
				streamInfoPanel.Visibility = String.IsNullOrEmpty(info) ? Visibility.Collapsed : Visibility.Visible;
			}
			renderingFps.Text = String.Format("rendering fps: {0:F1}", statistics.avgRenderingFps);
			decodingFps.Text = String.Format("decoding fps: {0:F1}", statistics.avgDecodingFps);
			noSignalPanel.Visibility =
				statistics.isNoSignal && !recordingsMode ? Visibility.Visible : Visibility.Hidden;

		}
		//------------------------------------------------------------ audio
		// The stream's audio, played by the player: muted whenever a video view opens (several
		// pages show video), at the volume last chosen in this session. The player learns the
		// settings, and tells what audio the stream has, through the video buffer's header.
		static int sessionVolume = 50;
		int audioVolume = sessionVolume;
		bool audioMuted = true;
		string shownAudioInfo = "";
		bool audioPlayable = false;

		void InitAudio() {
			volumeSlider.Value = audioVolume;
			volumeSlider.ValueChanged += (s, e) => {
				audioVolume = (int)Math.Round(e.NewValue);
				sessionVolume = audioVolume;
				ShowAudioState();
			};
			btnMute.Click += (s, e) => ToggleMute();
			ShowAudioState();
		}

		//------------------------------------------------------------ push-to-talk
		// Held down, the Talk button sends the PC's default microphone to the camera's speaker:
		// over the ONVIF audio backchannel when the camera offers one, else over HiChip / CamHi
		// cameras' own web server (they have no backchannel). Without either the button is shown
		// dimmed, its tooltip saying why. The camera's sound is muted while talking (its mic would
		// pick up its own speaker).
		ITalkBack talk;
		bool talkHeld;
		System.Windows.Threading.DispatcherTimer talkMessageTimer;

		void InitTalk(string streamUri, string user, string password) {
			string host;
			try {
				host = new Uri(streamUri).Host;
			} catch (Exception) {
				return;
			}
			var dispatcher = Dispatcher;
			Task.Run(() => {			//(always a pool thread: never the UI one, whatever task started the view)
				//the standard way first (ONVIF backchannel), then HiChip / CamHi's own
				string whyNot;
				ITalkBack found = OnvifBackchannelTalk.Probe(streamUri, user, password, out whyNot);
				var camera = host;
				if (found == null && user.Length > 0 && CamHiTalk.Probe(host, 80, user, password)) {
					found = new CamHiTalk(host, 80, user, password);
				}
				TalkLog.Write(camera, found != null ? "talk-back: " + found.Description : "no talk-back: " + whyNot);
				dispatcher.BeginInvoke(new Action(() => {
					if (talk != null) {
						return;
					}
					btnTalk.Visibility = Visibility.Visible;
					if (found == null) {
						talkUnavailable = "No talk-back: " + whyNot;
						btnTalk.ToolTip = talkUnavailable;
						btnTalk.Opacity = 0.5;
						btnTalk.Cursor = null;
						return;
					}
					talk = found;
					talkHint = "Hold to talk through the camera's speaker (" + found.Description + ")";
					btnTalk.ToolTip = talkHint;
					talk.Connected += () => dispatcher.BeginInvoke(new Action(() => {
						if (talkHeld) {
							ShowTalk("Talking...", true);
						}
					}));
					talk.Ended += failure => dispatcher.BeginInvoke(new Action(() => {
						if (failure != null) {
							TalkLog.Write(camera, "talking failed: " + failure);
							talkHeld = false;
							ShowTalk("Talk failed", false);
							btnTalk.ToolTip = "Talking failed: " + failure;
							ShowTalkLater("Talk", 4);
						}
					}));
					disposables.Add(Disposable.Create(() => talk.Abort()));	//(the view is closing: drop the connection at once)
				}));
			});
		}

		string talkHint = "", talkUnavailable;

		void StartTalk() {
			if (talk == null || talkHeld) {
				return;
			}
			if (talk.Busy) {
				ShowTalk("Wait...", false);			//(the last session is still closing)
				ShowTalkLater("Talk", 1.5);
				return;
			}
			talkHeld = true;
			btnTalk.ToolTip = talkHint;
			ShowTalk("Connecting...", true);
			talk.Start();
		}

		void StopTalk() {
			talkHeld = false;
			if (talk != null) {
				talk.Stop();
			}
			ShowTalk("Talk", false);
		}

		void ShowTalk(string text, bool active) {
			if (talkMessageTimer != null) {
				talkMessageTimer.Stop();
			}
			talkText.Text = text;
			btnTalk.Background = new SolidColorBrush(active ? System.Windows.Media.Color.FromArgb(0xD0, 0xD0, 0x20, 0x20) : System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
		}

		void ShowTalkLater(string text, double seconds) {
			if (talkMessageTimer == null) {
				talkMessageTimer = new System.Windows.Threading.DispatcherTimer();
				talkMessageTimer.Tick += (s, e) => {
					talkMessageTimer.Stop();
					if (!talkHeld) {
						talkText.Text = (string)talkMessageTimer.Tag;
					}
				};
			}
			talkMessageTimer.Stop();
			talkMessageTimer.Tag = text;
			talkMessageTimer.Interval = TimeSpan.FromSeconds(seconds);
			talkMessageTimer.Start();
		}

		void ToggleMute() {
			audioMuted = !audioMuted;
			if (!audioMuted && audioVolume == 0) {
				volumeSlider.Value = 50;		//(unmuted at 0: something to hear)
			}
			ShowAudioState();
		}

		// Pages draw things over the video (on Live video an alarm list covers all of it), which
		// take the mouse before the audio controls can, so presses on the audio panel are taken at
		// the window first (as the full-screen double-click is) and handled here.
		bool draggingVolume;

		bool AudioControlsAt(System.Windows.Input.MouseEventArgs e) {
			return IsVisible && audioPanel.IsVisible && Within(e, audioPanel) && !CoveredAt(e);
		}

		//(a control another page draws over the audio panel - the PTZ page's presets and its GoTo
		//button, say - keeps its clicks: only presses that would reach the panel or something passive
		//over it, such as the Live video alarm list, are the panel's)
		bool CoveredAt(System.Windows.Input.MouseEventArgs e) {
			var window = Window.GetWindow(this);
			if (window == null) {
				return false;
			}
			for (var element = window.InputHitTest(e.GetPosition(window)) as DependencyObject; element != null;
				element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element)) {
				if (element == audioPanel || element == this) {
					return false;
				}
				if (element is System.Windows.Controls.Primitives.ButtonBase || element is System.Windows.Controls.Primitives.TextBoxBase ||
					element is System.Windows.Controls.Primitives.Thumb || element is System.Windows.Controls.Primitives.RangeBase ||
					element is System.Windows.Controls.Primitives.Selector || element is System.Windows.Controls.ListBoxItem ||
					element is System.Windows.Controls.Expander || element is System.Windows.Controls.ComboBox) {
					return true;
				}
			}
			return false;
		}

		static bool Within(System.Windows.Input.MouseEventArgs e, FrameworkElement element) {
			var at = e.GetPosition(element);
			return at.X >= 0 && at.Y >= 0 && at.X < element.ActualWidth && at.Y < element.ActualHeight;
		}

		void SetVolumeAt(System.Windows.Input.MouseEventArgs e) {
			const double ends = 5;			//(about half the thumb: where the track starts and ends)
			var width = volumeSlider.ActualWidth - 2 * ends;
			if (width <= 0) {
				return;
			}
			var fraction = Math.Max(0, Math.Min(1, (e.GetPosition(volumeSlider).X - ends) / width));
			if (audioMuted && fraction > 0) {
				audioMuted = false;				//(turning it up while muted: wants to hear it)
			}
			volumeSlider.Value = Math.Round(fraction * 100);
			ShowAudioState();
		}

		void OwnerPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e) {
			if (e.ChangedButton != System.Windows.Input.MouseButton.Left || !AudioControlsAt(e)) {
				return;
			}
			e.Handled = true;
			if (talk != null && btnTalk.IsVisible && Within(e, btnTalk)) {
				StartTalk();
				WatchHold();
			} else if (!audioPlayable) {
				return;
			} else if (Within(e, btnMute)) {
				if (e.ClickCount == 1) {
					ToggleMute();
				}
			} else if (Within(e, volumeSlider)) {
				draggingVolume = true;
				SetVolumeAt(e);
				WatchHold();
			}
		}

		// A held Talk button or a volume drag is followed through the window's own mouse events, never
		// by capturing the mouse (a capture left behind would keep every click in this view), and a
		// timer ends it once the physical button is up, wherever the mouse went meanwhile.
		System.Windows.Threading.DispatcherTimer holdTimer;

		void WatchHold() {
			if (holdTimer == null) {
				holdTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
				holdTimer.Tick += (s, e) => {
					if (System.Windows.Input.Mouse.LeftButton != System.Windows.Input.MouseButtonState.Pressed || !IsVisible) {
						EndHold();
					}
				};
			}
			holdTimer.Start();
		}

		void EndHold() {
			if (holdTimer != null) {
				holdTimer.Stop();
			}
			draggingVolume = false;
			if (talkHeld) {
				StopTalk();
			}
		}

		void OwnerPreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e) {
			if (draggingVolume) {
				SetVolumeAt(e);
			}
		}

		void OwnerPreviewMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e) {
			if (e.ChangedButton == System.Windows.Input.MouseButton.Left && (draggingVolume || talkHeld)) {
				EndHold();
			}
		}

		void OwnerDeactivated(object sender, EventArgs e) {
			EndHold();
		}

		void OwnerPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e) {
			if (!AudioControlsAt(e) || !audioPlayable) {
				return;
			}
			e.Handled = true;
			volumeSlider.Value = Math.Max(0, Math.Min(100, volumeSlider.Value + (e.Delta > 0 ? 5 : -5)));
		}

		void ShowAudioState() {
			bool silent = audioMuted || audioVolume == 0 || !audioPlayable;
			speakerWaves.Visibility = silent ? Visibility.Collapsed : Visibility.Visible;
			speakerMuted.Visibility = silent ? Visibility.Visible : Visibility.Collapsed;
			speakerBody.Opacity = audioPlayable ? 1.0 : 0.5;
			speakerMuted.Opacity = audioPlayable ? 1.0 : 0.5;
			btnMute.IsEnabled = audioPlayable;
			btnMute.ToolTip = audioMuted ? "Unmute" : "Mute";
			volumeSlider.Visibility = audioPlayable ? Visibility.Visible : Visibility.Collapsed;
		}

		void UpdateAudio(VideoBuffer videoBuffer) {
			string info;
			using (var md = videoBuffer.Lock()) {
				md.value.audioVolume = audioVolume;
				md.value.audioMuted = audioMuted || talkHeld;
				info = md.value.audioInfo;
			}
			if (info == shownAudioInfo) {
				return;
			}
			shownAudioInfo = info;
			if (String.IsNullOrEmpty(info)) {
				audioPanel.Visibility = Visibility.Collapsed;		//(the stream isn't open yet)
				return;
			}
			audioPlayable = info != "none" && !info.EndsWith(")");
			audioInfo.Text = info == "none" ? "No audio" : info;
			audioPanel.ToolTip = info == "none" ? "This stream has no audio track" :
				!audioPlayable ? "This audio format isn't supported" : null;
			audioPanel.Visibility = Visibility.Visible;
			ShowAudioState();
		}

		private void BaseVideoPlayer_Loaded(object sender, RoutedEventArgs e) {
			WatchOwnerKeys(Window.GetWindow(this));

		}
		//------------------------------------------------------------ full screen
		// The video alone on the whole screen (the one ODM is on): double-click it or
		// press F11; Esc, F11 or another double-click goes back. The full-screen window
		// shows the same picture, so it plays on without a copy.
		Window fullScreen;
		Window ownerWindow;

		void ToggleFullScreen() {
			if (fullScreen != null) {
				CloseFullScreen();
				return;
			}
			if (_imgVIew.Source == null) {
				return;
			}
			var owner = Window.GetWindow(this);
			var grid = new Grid();
			grid.Children.Add(new Image { Source = _imgVIew.Source, Stretch = Stretch.Uniform });
			//(the player's NO SIGNAL warning, shown here too when the stream stops)
			var noSignal = new TextBlock { Foreground = Brushes.White, FontSize = 36, FontWeight = FontWeights.Bold };
			noSignal.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = captionNoSignal });
			var noSignalBox = new Border {
				Child = noSignal, Padding = new Thickness(24, 4, 24, 4), CornerRadius = new CornerRadius(4),
				Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x7F, 0xFF, 0, 0)),
				BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x7F, 0xFF, 0, 0)), BorderThickness = new Thickness(4),
				HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
			};
			noSignalBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = noSignalPanel });
			grid.Children.Add(noSignalBox);
			//(the stream's codec and size)
			var info = new TextBlock { Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 16 };
			info.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = streamInfo });
			var infoBox = new Border {
				Child = info, Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x7F, 0, 0, 0)), CornerRadius = new CornerRadius(3),
				Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(12),
				HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
			};
			infoBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("Text") {
				Source = streamInfo, Converter = new EmptyTextHidden()
			});
			grid.Children.Add(infoBox);
			fullScreen = new Window {
				Content = grid, Background = Brushes.Black,
				WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
				Owner = owner, Title = owner != null ? owner.Title : "ODM"
			};
			if (owner != null) {
				//(placed on ODM's screen first: maximizing then fills that screen)
				fullScreen.WindowStartupLocation = WindowStartupLocation.Manual;
				fullScreen.Left = owner.Left + 40;
				fullScreen.Top = owner.Top + 40;
				fullScreen.Width = 320;
				fullScreen.Height = 240;
			}
			fullScreen.KeyDown += (s, e) => {
				if (e.Key == System.Windows.Input.Key.Escape || e.Key == System.Windows.Input.Key.F11) {
					CloseFullScreen();
					e.Handled = true;
				}
			};
			fullScreen.MouseDoubleClick += (s, e) => CloseFullScreen();
			var window = fullScreen;
			fullScreen.Closed += (s, e) => {
				if (fullScreen == window) {
					fullScreen = null;
				}
			};
			fullScreen.Show();
			fullScreen.WindowState = WindowState.Maximized;
			fullScreen.Activate();
		}

		//(double-clicks on the pause/play button, an editor's shapes, text boxes and the like are theirs)
		static bool Interactive(DependencyObject element) {
			for (; element != null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element)) {
				if (element is System.Windows.Controls.Primitives.ButtonBase || element is System.Windows.Shapes.Shape ||
					element is System.Windows.Controls.Primitives.TextBoxBase || element is System.Windows.Controls.Primitives.Thumb) {
					return true;
				}
			}
			return false;
		}

		//(the full-screen copy of the stream-info label: hidden while it has no text)
		class EmptyTextHidden : System.Windows.Data.IValueConverter {
			public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) {
				return String.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;
			}
			public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) {
				throw new NotSupportedException();
			}
		}

		void CloseFullScreen() {
			var window = fullScreen;
			fullScreen = null;
			if (window != null) {
				window.Close();
			}
		}

		//F11 in ODM's window (while this video is showing), or a double-click on the video,
		//goes full screen. Taken at the window, after everything under the mouse has had the
		//double-click (bubbling, handled ones too: what's drawn over the video, e.g. analytics,
		//gets the clicks, and containers such as a ScrollViewer mark every click handled), and
		//never taken from them - but not acted on when it is on something interactive drawn over
		//the video (a region editor's lines, points and filled region, buttons, text boxes), whose
		//gesture it is; F11 works there too.
		System.Windows.Input.MouseButtonEventHandler ownerMouseDown;

		void WatchOwnerKeys(Window owner) {
			if (ownerMouseDown == null) {
				ownerMouseDown = OwnerMouseDown;
			}
			if (ownerWindow != null) {
				ownerWindow.PreviewMouseDown -= OwnerPreviewMouseDown;
				ownerWindow.PreviewMouseWheel -= OwnerPreviewMouseWheel;
				ownerWindow.PreviewMouseMove -= OwnerPreviewMouseMove;
				ownerWindow.PreviewMouseUp -= OwnerPreviewMouseUp;
				ownerWindow.Deactivated -= OwnerDeactivated;
				EndHold();
				ownerWindow.PreviewKeyDown -= OwnerPreviewKeyDown;
				ownerWindow.RemoveHandler(UIElement.MouseLeftButtonDownEvent, ownerMouseDown);
			}
			ownerWindow = owner;
			if (ownerWindow != null) {
				ownerWindow.PreviewMouseDown += OwnerPreviewMouseDown;
				ownerWindow.PreviewMouseWheel += OwnerPreviewMouseWheel;
				ownerWindow.PreviewMouseMove += OwnerPreviewMouseMove;
				ownerWindow.PreviewMouseUp += OwnerPreviewMouseUp;
				ownerWindow.Deactivated += OwnerDeactivated;
				ownerWindow.PreviewKeyDown += OwnerPreviewKeyDown;
				ownerWindow.AddHandler(UIElement.MouseLeftButtonDownEvent, ownerMouseDown, true);
			}
		}

		void OwnerMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e) {
			if (e.ClickCount != 2 || !IsVisible || Interactive(e.OriginalSource as DependencyObject) || AudioControlsAt(e)) {
				return;
			}
			var at = e.GetPosition(_imgVIew);
			if (at.X < 0 || at.Y < 0 || at.X > _imgVIew.ActualWidth || at.Y > _imgVIew.ActualHeight) {
				return;
			}
			e.Handled = true;
			Dispatcher.BeginInvoke(new Action(ToggleFullScreen), System.Windows.Threading.DispatcherPriority.Input);
		}

		void OwnerPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) {
			if (e.Key == System.Windows.Input.Key.F11 && IsVisible) {
				ToggleFullScreen();
				e.Handled = true;
			}
		}

		private void NotifyPropertyChanged(String info) {
			var prop_changed = this.PropertyChanged;
			if (prop_changed != null) {
				prop_changed(this, new PropertyChangedEventArgs(info));
			}
		}
		public event PropertyChangedEventHandler PropertyChanged;
	}

	public class VideoPlayerActivityModel {
		public VideoPlayerActivityModel(StreamSetup streamSetup, string profileToken, bool showStreamUrl, IMetadataReceiver metadataReceiver) {
			this.profile = null;
			this.profileToken = profileToken;
			this.streamSetup = streamSetup;
			this.showStreamUrl = showStreamUrl;
			this.metadataReceiver = metadataReceiver;
		}
		public VideoPlayerActivityModel(StreamSetup streamSetup, Profile profile, bool showStreamUrl, IMetadataReceiver metadataReceiver) {
			this.profile = profile;
			this.profileToken = profile.token;
			this.streamSetup = streamSetup;
			this.showStreamUrl = showStreamUrl;
			this.metadataReceiver = metadataReceiver;
		}

		public VideoPlayerActivityModel(StreamSetup streamSetup, string profileToken, bool showStreamUrl) {
			this.profile = null;
			this.profileToken = profileToken;
			this.streamSetup = streamSetup;
			this.showStreamUrl = showStreamUrl;
			this.metadataReceiver = null;
		}
		public VideoPlayerActivityModel(StreamSetup streamSetup, Profile profile, bool showStreamUrl) {
			this.profile = profile;
			this.profileToken = profile.token;
			this.streamSetup = streamSetup;
			this.showStreamUrl = showStreamUrl;
			this.metadataReceiver = null;
		}
		public readonly Profile profile;
		public readonly string profileToken;
		public readonly StreamSetup streamSetup;
		public readonly bool showStreamUrl;
		public readonly IMetadataReceiver metadataReceiver;
	}
	public interface IVideoPlayerActivity {
		FSharpAsync<Unit> Run(IUnityContainer ctx, VideoPlayerActivityModel model);
	}
}
