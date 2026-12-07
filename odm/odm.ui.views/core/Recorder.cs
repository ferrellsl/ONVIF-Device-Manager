using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using utils;

namespace odm.ui.core {

	/// <summary>
	/// ODM's side of the ODM Recorder service (odm-recorder.exe): its settings, which ODM writes
	/// (recorder.ini), its status, which the service writes (status.ini), both in
	/// C:\ProgramData\ODM Recorder, and the recordings it leaves in the recordings folder.
	/// </summary>
	public static class Recorder {
		public const string ServiceName = "ODMRecorder";

		public static string DataFolder {
			get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ODM Recorder"); }
		}
		public static string SettingsPath { get { return Path.Combine(DataFolder, "recorder.ini"); } }
		public static string StatusPath { get { return Path.Combine(DataFolder, "status.ini"); } }
		public static string LogPath { get { return Path.Combine(DataFolder, "recorder.log"); } }

		/// <summary>odm-recorder.exe, next to odm.exe</summary>
		public static string ProgramPath {
			get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "odm-recorder.exe"); }
		}

		/// <summary>whether the service is installed and running ("" when it is, else why not)</summary>
		public static string ServiceProblem() {
			try {
				using (var service = new ServiceController(ServiceName)) {
					var status = service.Status;
					if (status == ServiceControllerStatus.Running) {
						return "";
					}
					return "The ODM Recorder service is " + status.ToString().ToLowerInvariant() + ".";
				}
			} catch (InvalidOperationException) {
				return "The ODM Recorder service isn't installed (reinstall ODM to add it).";
			} catch (Exception err) {
				return "Can't check the ODM Recorder service: " + err.Message;
			}
		}

		/// <summary>starts the service if it is installed but stopped (ODM runs as administrator)</summary>
		public static void StartService() {
			try {
				using (var service = new ServiceController(ServiceName)) {
					if (service.Status == ServiceControllerStatus.Stopped) {
						service.Start();
					}
				}
			} catch (Exception err) {
				dbg.Error(err);
			}
		}

		static readonly byte[] entropy = Encoding.ASCII.GetBytes("ODM Recorder");

		/// <summary>a password encrypted for this computer, as the service reads it (DPAPI, machine scope)</summary>
		public static string Protect(string password) {
			if (String.IsNullOrEmpty(password)) {
				return "";
			}
			var sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), entropy, DataProtectionScope.LocalMachine);
			return Convert.ToBase64String(sealedBytes);
		}

		/// <summary>a camera's id in the settings: its device address and video source</summary>
		public static string CameraId(Uri deviceUri, string videoSourceToken) {
			var id = deviceUri.Host + "_" + deviceUri.Port;
			if (!String.IsNullOrEmpty(videoSourceToken)) {
				id += "_" + videoSourceToken;
			}
			var clean = new StringBuilder();
			foreach (var c in id) {
				clean.Append(Char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
			}
			return clean.ToString();
		}

		/// <summary>a camera's name as a folder name, the way the service makes it</summary>
		public static string FolderName(string name) {
			var invalid = "<>:\"/\\|?*";
			var sb = new StringBuilder();
			foreach (var c in name ?? "") {
				sb.Append(c < 32 || invalid.IndexOf(c) >= 0 ? '_' : c);
			}
			var result = sb.ToString().Trim(' ').TrimEnd('.', ' ');
			if (result.Length == 0) {
				result = "camera";
			}
			var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
				"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
			if (reserved.Any(r => String.Equals(r, result, StringComparison.OrdinalIgnoreCase))) {
				result += "_";
			}
			return result;
		}

		/// <summary>a mapped drive letter (Z:\...) as the \\server\share path behind it: a service can't
		/// see the drive letters of a user's session</summary>
		public static string UncPath(string path) {
			if (String.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':') {
				return path;
			}
			try {
				var drive = new DriveInfo(path.Substring(0, 2));
				if (drive.DriveType != DriveType.Network) {
					return path;
				}
				var length = 1024;
				var remote = new StringBuilder(length);
				if (WNetGetConnection(path.Substring(0, 2), remote, ref length) == 0) {
					return remote.ToString().TrimEnd('\\') + path.Substring(2);
				}
			} catch (Exception err) {
				dbg.Error(err);
			}
			return path;
		}

		[System.Runtime.InteropServices.DllImport("mpr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
		static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
	}

	/// <summary>an INI file as the recorder writes and reads it: UTF-16, sections in order</summary>
	public class IniFile {
		public readonly List<KeyValuePair<string, List<KeyValuePair<string, string>>>> sections =
			new List<KeyValuePair<string, List<KeyValuePair<string, string>>>>();

		public static IniFile Read(string path) {
			var ini = new IniFile();
			if (!File.Exists(path)) {
				return ini;
			}
			List<KeyValuePair<string, string>> current = null;
			foreach (var raw in File.ReadAllLines(path)) {
				var line = raw.Trim();
				if (line.Length == 0 || line.StartsWith(";")) {
					continue;
				}
				if (line.StartsWith("[") && line.EndsWith("]")) {
					current = new List<KeyValuePair<string, string>>();
					ini.sections.Add(new KeyValuePair<string, List<KeyValuePair<string, string>>>(line.Substring(1, line.Length - 2), current));
					continue;
				}
				var eq = line.IndexOf('=');
				if (current != null && eq > 0) {
					current.Add(new KeyValuePair<string, string>(line.Substring(0, eq).Trim(), line.Substring(eq + 1)));
				}
			}
			return ini;
		}

		public List<KeyValuePair<string, string>> Section(string name, bool create) {
			foreach (var s in sections) {
				if (String.Equals(s.Key, name, StringComparison.OrdinalIgnoreCase)) {
					return s.Value;
				}
			}
			if (!create) {
				return null;
			}
			var list = new List<KeyValuePair<string, string>>();
			sections.Add(new KeyValuePair<string, List<KeyValuePair<string, string>>>(name, list));
			return list;
		}

		public string Get(string section, string key, string fallback = "") {
			var s = Section(section, false);
			if (s == null) {
				return fallback;
			}
			foreach (var kv in s) {
				if (String.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) {
					return kv.Value;
				}
			}
			return fallback;
		}

		public int GetInt(string section, string key, int fallback) {
			int value;
			return Int32.TryParse(Get(section, key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
		}

		public void Set(string section, string key, string value) {
			var s = Section(section, true);
			for (int i = 0; i < s.Count; ++i) {
				if (String.Equals(s[i].Key, key, StringComparison.OrdinalIgnoreCase)) {
					s[i] = new KeyValuePair<string, string>(s[i].Key, value);
					return;
				}
			}
			s.Add(new KeyValuePair<string, string>(key, value));
		}

		/// <summary>writes it whole, then puts it in place (the service never reads half a file)</summary>
		public void Write(string path) {
			var sb = new StringBuilder();
			sb.Append("; ODM Recorder settings, written by ODM (passwords are encrypted for this computer)\r\n");
			foreach (var s in sections) {
				sb.Append("[").Append(s.Key).Append("]\r\n");
				foreach (var kv in s.Value) {
					sb.Append(kv.Key).Append("=").Append((kv.Value ?? "").Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
				}
			}
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			var temporary = path + ".new";
			File.WriteAllText(temporary, sb.ToString(), Encoding.Unicode);
			if (File.Exists(path)) {
				File.Replace(temporary, path, null);
			} else {
				File.Move(temporary, path);
			}
		}
	}

	/// <summary>a recording file, read from its name</summary>
	public class RecordingFile {
		public string path;
		public DateTimeOffset start;
		public DateTimeOffset end;
		public bool finished;		//(false: being written, or cut short; end is estimated)

		public long StartMs { get { return start.ToUnixTimeMilliseconds(); } }
		public long EndMs { get { return end.ToUnixTimeMilliseconds(); } }

		static bool ParseTime(string text, DateTime day, out DateTimeOffset moment) {
			moment = default(DateTimeOffset);
			if (text.Length < 11) {
				return false;
			}
			int h, m, s, oh, om;
			if (!Int32.TryParse(text.Substring(0, 2), out h) || !Int32.TryParse(text.Substring(2, 2), out m) ||
				!Int32.TryParse(text.Substring(4, 2), out s) || (text[6] != '+' && text[6] != '-') ||
				!Int32.TryParse(text.Substring(7, 2), out oh) || !Int32.TryParse(text.Substring(9, 2), out om) ||
				h > 23 || m > 59 || s > 59 || oh > 14 || om > 59) {
				return false;
			}
			var offset = new TimeSpan(oh, om, 0);
			if (text[6] == '-') {
				offset = -offset;
			}
			moment = new DateTimeOffset(day.Year, day.Month, day.Day, h, m, s, offset);
			return true;
		}

		/// <summary>"HHMMSS-0700.mkv" or "HHMMSS-0700_HHMMSS-0700.mkv" in the folder of its day</summary>
		public static RecordingFile Parse(string path, DateTime day) {
			var name = Path.GetFileName(path);
			if (!name.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) {
				return null;
			}
			var stem = name.Substring(0, name.Length - 4);
			var r = new RecordingFile { path = path };
			if (!ParseTime(stem, day, out r.start)) {
				return null;
			}
			if (stem.Length == 11) {
				r.finished = false;
				r.end = r.start;
				return r;
			}
			if (stem.Length != 23 || stem[11] != '_' || !ParseTime(stem.Substring(12), day, out r.end)) {
				return null;
			}
			while (r.end < r.start) {
				r.end = r.end.AddDays(1);
			}
			r.finished = true;
			return r;
		}
	}

	/// <summary>a camera's recordings in the recordings folder, by day</summary>
	public static class RecordingIndex {
		/// <summary>the days with recordings, newest first</summary>
		public static List<DateTime> Days(string cameraFolder) {
			var days = new List<DateTime>();
			if (!Directory.Exists(cameraFolder)) {
				return days;
			}
			foreach (var dir in Directory.GetDirectories(cameraFolder)) {
				DateTime day;
				if (DateTime.TryParseExact(Path.GetFileName(dir), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day) &&
					Directory.EnumerateFiles(dir, "*.mkv").Any()) {
					days.Add(day);
				}
			}
			days.Sort((a, b) => b.CompareTo(a));
			return days;
		}

		/// <summary>the recordings of a day, in order; a file being written (or cut short) is taken to
		/// run to the next one, or to now, at most segmentMinutes</summary>
		public static List<RecordingFile> Files(string cameraFolder, DateTime day, int segmentMinutes) {
			var list = new List<RecordingFile>();
			var dir = Path.Combine(cameraFolder, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
			if (!Directory.Exists(dir)) {
				return list;
			}
			foreach (var file in Directory.EnumerateFiles(dir, "*.mkv")) {
				var r = RecordingFile.Parse(file, day);
				if (r != null) {
					list.Add(r);
				}
			}
			list.Sort((a, b) => a.start.CompareTo(b.start));
			var now = DateTimeOffset.Now;
			for (int i = 0; i < list.Count; ++i) {
				if (list[i].finished) {
					continue;
				}
				var limit = list[i].start.AddMinutes(Math.Max(1, segmentMinutes));
				var end = i + 1 < list.Count ? list[i + 1].start : now;
				list[i].end = end < limit ? end : limit;
				if (list[i].end < list[i].start) {
					list[i].end = list[i].start;
				}
			}
			return list;
		}

		/// <summary>the url that has the player play these recordings, in order</summary>
		public static string PlayerUrl(IEnumerable<RecordingFile> files) {
			var sb = new StringBuilder();
			foreach (var f in files) {
				sb.Append(f.StartMs.ToString(CultureInfo.InvariantCulture)).Append(' ')
					.Append(Math.Max(0, f.EndMs - f.StartMs).ToString(CultureInfo.InvariantCulture)).Append(' ')
					.Append(f.path).Append('\n');
			}
			return "odmplay:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
		}
	}
}
