using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace odm.ui.controls {

	/// <summary>
	/// A day of recordings as a bar: the recorded spans shaded (gaps left empty), hour marks, the
	/// position being played, and the start and end marks of a clip to export. Click or drag to go
	/// somewhere; the mouse wheel (or Zoom) shows 24 h, 4 h, 1 h or 15 min around the position.
	/// Times are ms since 1970 (UTC), shown in local time.
	/// </summary>
	public class RecordingTimeline : FrameworkElement {
		public RecordingTimeline() {
			MinHeight = 46;
			Cursor = Cursors.Hand;
			Focusable = false;
			SnapsToDevicePixels = true;
			ToolTip = "Click or drag to go to a moment; the mouse wheel zooms";
		}

		/// <summary>the user clicked or dragged to this moment</summary>
		public event Action<long> Seek;

		List<KeyValuePair<long, long>> spans = new List<KeyValuePair<long, long>>();
		long dayStart, dayEnd;
		long position = -1;
		long markStart = -1, markEnd = -1;
		static readonly long[] zooms = { 24 * 3600000L, 4 * 3600000L, 3600000L, 15 * 60000L };
		int zoom = 0;

		/// <summary>the day shown (local midnight to midnight) and its recorded spans</summary>
		public void SetDay(long dayStartMs, long dayEndMs, IEnumerable<KeyValuePair<long, long>> recorded) {
			dayStart = dayStartMs;
			dayEnd = dayEndMs;
			spans = new List<KeyValuePair<long, long>>(recorded);
			InvalidateVisual();
		}

		public long Position {
			get { return position; }
			set {
				if (position != value) {
					position = value;
					InvalidateVisual();
				}
			}
		}

		public void SetMarks(long start, long end) {
			markStart = start;
			markEnd = end;
			InvalidateVisual();
		}

		public string ZoomName {
			get {
				var span = zooms[zoom];
				return span >= 3600000 ? (span / 3600000) + " h" : (span / 60000) + " min";
			}
		}

		public void ZoomIn() {
			if (zoom < zooms.Length - 1) {
				++zoom;
				InvalidateVisual();
			}
		}

		public void ZoomOut() {
			if (zoom > 0) {
				--zoom;
				InvalidateVisual();
			}
		}

		/// <summary>the window shown: the whole day, or the zoom's span around the position</summary>
		void Window(out long from, out long to) {
			var span = Math.Min(zooms[zoom], Math.Max(1, dayEnd - dayStart));
			if (zoom == 0 || dayEnd <= dayStart) {
				from = dayStart;
				to = dayEnd;
				return;
			}
			var center = position >= 0 ? position : dayStart;
			from = Math.Max(dayStart, center - span / 2);
			to = from + span;
			if (to > dayEnd) {
				to = dayEnd;
				from = Math.Max(dayStart, to - span);
			}
		}

		double X(long moment, long from, long to) {
			return (moment - from) * ActualWidth / Math.Max(1, to - from);
		}

		protected override void OnRender(DrawingContext dc) {
			long from, to;
			Window(out from, out to);
			var width = ActualWidth;
			var barTop = 4.0;
			var barHeight = Math.Max(14, ActualHeight - 22);
			dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)), null, new Rect(0, barTop, width, barHeight));
			if (to <= from) {
				return;
			}
			var recorded = new SolidColorBrush(Color.FromRgb(0x3C, 0x9C, 0x5A));
			foreach (var s in spans) {
				if (s.Value <= from || s.Key >= to) {
					continue;
				}
				var x1 = X(Math.Max(s.Key, from), from, to);
				var x2 = X(Math.Min(s.Value, to), from, to);
				dc.DrawRectangle(recorded, null, new Rect(x1, barTop, Math.Max(1, x2 - x1), barHeight));
			}
			// the clip to export
			if (markStart >= 0) {
				var end = markEnd > markStart ? markEnd : position;
				if (end > markStart) {
					var x1 = X(Math.Max(markStart, from), from, to);
					var x2 = X(Math.Min(end, to), from, to);
					if (x2 > x1) {
						dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x70, 0x40, 0x90, 0xFF)), null, new Rect(x1, barTop, x2 - x1, barHeight));
					}
				}
			}
			// ticks and their times: every hour, or finer when zoomed
			long step = to - from > 8 * 3600000L ? 3600000L : to - from > 2 * 3600000L ? 1800000L : to - from > 1800000L ? 600000L : 60000L;
			int labelEvery = to - from > 8 * 3600000L ? 3 : 1;
			var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)), 1);
			var typeface = new Typeface("Segoe UI");
			var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
			var localOffset = (long)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(from)).TotalMilliseconds;
			long first = ((from + localOffset) / step + 1) * step - localOffset;
			int index = (int)(((from + localOffset) / step + 1) % labelEvery);
			for (long t = first; t < to; t += step, ++index) {
				var x = Math.Round(X(t, from, to)) + 0.5;
				dc.DrawLine(tickPen, new Point(x, barTop + barHeight - 4), new Point(x, barTop + barHeight + 3));
				if (index % labelEvery == 0) {
					var text = DateTimeOffset.FromUnixTimeMilliseconds(t).ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
					var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, Brushes.Gray, dpi);
					var tx = Math.Max(0, Math.Min(width - ft.Width, x - ft.Width / 2));
					dc.DrawText(ft, new Point(tx, barTop + barHeight + 3));
				}
			}
			// the position
			if (position >= from && position <= to) {
				var x = Math.Round(X(position, from, to)) + 0.5;
				dc.DrawLine(new Pen(Brushes.Orange, 2), new Point(x, 0), new Point(x, barTop + barHeight + 4));
			}
		}

		long MomentAt(double x) {
			long from, to;
			Window(out from, out to);
			var m = from + (long)(Math.Max(0, Math.Min(ActualWidth, x)) / Math.Max(1, ActualWidth) * (to - from));
			return m;
		}

		protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
			base.OnMouseLeftButtonDown(e);
			CaptureMouse();
			GoTo(e.GetPosition(this).X);
			e.Handled = true;
		}

		protected override void OnMouseMove(MouseEventArgs e) {
			base.OnMouseMove(e);
			if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) {
				GoTo(e.GetPosition(this).X);
			}
		}

		protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
			base.OnMouseLeftButtonUp(e);
			if (IsMouseCaptured) {
				ReleaseMouseCapture();
				GoTo(e.GetPosition(this).X);		//(where the drag ended, always)
			}
		}

		protected override void OnLostMouseCapture(MouseEventArgs e) {
			base.OnLostMouseCapture(e);
		}

		long lastSeekTick;
		void GoTo(double x) {
			var moment = MomentAt(x);
			position = moment;
			InvalidateVisual();
			// (dragging: at most ~8 seeks a second)
			var now = Environment.TickCount;
			if (Seek != null && (now - lastSeekTick > 120 || !IsMouseCaptured)) {
				lastSeekTick = now;
				Seek(moment);
			}
		}

		protected override void OnMouseWheel(MouseWheelEventArgs e) {
			base.OnMouseWheel(e);
			if (e.Delta > 0) {
				ZoomIn();
			} else {
				ZoomOut();
			}
			if (ZoomChanged != null) {
				ZoomChanged();
			}
			e.Handled = true;
		}

		public event Action ZoomChanged;
	}
}
