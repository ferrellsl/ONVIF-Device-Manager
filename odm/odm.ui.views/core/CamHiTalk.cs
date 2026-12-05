using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using utils;

namespace odm.ui.core {
	/// <summary>
	/// Push-to-talk for HiChip / CamHi cameras, which have no ONVIF audio backchannel but take
	/// talk audio over their own web server (port 80, Basic auth), as the CamHi app does on the
	/// LAN - documented by the MIT-licensed project github.com/indevor/camhi-http-talk:
	///   GET /call_invite.cgi?chn=1&amp;type=g711a&amp;  -> 200 with "Session-ID: n"
	///   POST http://host/call_invite.cgi?sessid=n HTTP/1.1  (on the same connection)
	///   then frames: a 20-byte header (bytes 2-3 big-endian 16 + payload length, bytes 8-11
	///   big-endian timestamp) and G.711 A-law, 8 kHz mono.
	/// The camera trusts the length field - a wrong one makes it reboot - so every frame is the
	/// same 20 ms (160 bytes). Ending a session takes the camera a moment; a new one started
	/// before that can leave its speaker muted, so a session is half-closed and given 1.2 s.
	/// </summary>
	public sealed class CamHiTalk {
		const int rate = 8000;
		const int frameBytes = 160;				//(20 ms)
		const int cushionFrames = 10;			//(200 ms of silence first: the camera's jitter cushion)
		const int settleMilliseconds = 1200;

		readonly string host;
		readonly int port;
		readonly string user, password;
		readonly object sync = new object();
		Thread thread;
		volatile bool stopRequested;

		public CamHiTalk(string host, int port, string user, string password) {
			this.host = host;
			this.port = port;
			this.user = user;
			this.password = password;
		}

		/// <summary>whether a session (or its closing) is under way</summary>
		public bool Busy { get { lock (sync) { return thread != null; } } }

		/// <summary>called (on the talk thread) once the camera has accepted the session</summary>
		public event Action Connected;
		/// <summary>called (on the talk thread) when it ends: null when it ended normally, else why it failed</summary>
		public event Action<string> Ended;

		/// <summary>whether the camera looks like a HiChip one: its read-only info CGI answers (with the login)</summary>
		public static bool Probe(string host, int port, string user, string password) {
			try {
				using (var client = Connect(host, port, 4000)) {
					var stream = client.GetStream();
					Send(stream, "GET /cgi-bin/hi3510/param.cgi?cmd=getserverinfo HTTP/1.0\r\nHost: " + host +
						"\r\nAuthorization: Basic " + Credentials(user, password) + "\r\n\r\n");
					string head, body;
					ReadHttp(stream, out head, out body, true);
					return head.StartsWith("HTTP/1.") && head.Contains(" 200 ") && body.Contains("var ");	//(Hi3510 CGI answers: var name="value";)
				}
			} catch (Exception) {
				return false;
			}
		}

		/// <summary>starts talking: the microphone goes to the camera until Stop</summary>
		public bool Start() {
			lock (sync) {
				if (thread != null) {
					return false;
				}
				stopRequested = false;
				thread = new Thread(Run) { IsBackground = true, Name = "CamHi talk" };
				thread.Start();
				return true;
			}
		}

		public void Stop() {
			stopRequested = true;
		}

		void Run() {
			string failure = null;
			try {
				Talk();
			} catch (Exception err) {
				failure = err.Message;
				dbg.Error(err);
			} finally {
				lock (sync) {
					thread = null;
				}
				var ended = Ended;
				if (ended != null) {
					ended(failure);
				}
			}
		}

		void Talk() {
			TcpClient client = null;
			for (int attempt = 1; client == null; ++attempt) {
				if (stopRequested) {
					return;
				}
				string error;
				client = Open(out error);
				if (client == null) {
					if (attempt >= 3 || error.Contains("401")) {
						throw new Exception(error);
					}
					Thread.Sleep(1500 * attempt);		//(still closing the last session)
				}
			}
			using (client)
			using (var microphone = new Microphone(rate, frameBytes)) {
				var stream = client.GetStream();
				var connected = Connected;
				if (connected != null) {
					connected();
				}
				uint timestamp = 0;
				var silence = new byte[frameBytes];
				for (int i = 0; i < frameBytes; ++i) {
					silence[i] = 0xD5;
				}
				for (int i = 0; i < cushionFrames; ++i) {
					SendFrame(stream, silence, ref timestamp);
				}
				var pcm = new short[frameBytes];
				var alaw = new byte[frameBytes];
				microphone.Start();
				while (!stopRequested) {
					if (!microphone.Read(pcm)) {
						Thread.Sleep(5);
						continue;
					}
					for (int i = 0; i < frameBytes; ++i) {
						alaw[i] = ALaw(pcm[i]);
					}
					SendFrame(stream, alaw, ref timestamp);
				}
				microphone.Stop();
				try {
					client.Client.Shutdown(SocketShutdown.Send);	//(the camera ends its session at once)
				} catch (Exception) {
				}
				Thread.Sleep(settleMilliseconds);
			}
		}

		TcpClient Open(out string error) {
			TcpClient client = null;
			try {
				client = Connect(host, port, 6000);
				var stream = client.GetStream();
				Send(stream, "GET /call_invite.cgi?chn=1&type=g711a& HTTP/1.1\r\nHost: " + host +
					"\r\nAuthorization: Basic " + Credentials(user, password) + "\r\nConnection: keep-alive\r\n\r\n");
				string head, body;
				ReadHttp(stream, out head, out body, false);
				var status = head.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
				string session = null;
				foreach (var line in body.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)) {
					var colon = line.IndexOf(':');
					if (colon > 0 && line.Substring(0, colon).Trim().Equals("Session-ID", StringComparison.OrdinalIgnoreCase)) {
						session = line.Substring(colon + 1).Trim();
					}
				}
				if (!status.Contains(" 200 ") || String.IsNullOrEmpty(session)) {
					error = status.Length == 0 ? "the camera didn't answer" :
						status.Contains(" 401 ") ? "the camera refused the login (401)" :
						"the camera didn't accept talk audio (" + status + ")";
					client.Close();
					return null;
				}
				Send(stream, "POST http://" + host + "/call_invite.cgi?sessid=" + session + " HTTP/1.1\r\nHost: " + host + "\r\n\r\n");
				Thread.Sleep(350);
				error = null;
				return client;
			} catch (Exception err) {
				if (client != null) {
					client.Close();
				}
				error = "couldn't reach the camera (" + err.Message + ")";
				return null;
			}
		}

		static TcpClient Connect(string host, int port, int timeout) {
			var client = new TcpClient();
			var connecting = client.BeginConnect(host, port, null, null);
			if (!connecting.AsyncWaitHandle.WaitOne(timeout)) {
				client.Close();
				throw new TimeoutException("no answer from " + host + ":" + port);
			}
			client.EndConnect(connecting);
			client.NoDelay = true;
			client.ReceiveTimeout = 6000;
			client.SendTimeout = 6000;
			return client;
		}

		static string Credentials(string user, string password) {
			return Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));
		}

		static void Send(Stream stream, string text) {
			var bytes = Encoding.ASCII.GetBytes(text);
			stream.Write(bytes, 0, bytes.Length);
		}

		static readonly byte[] frame = new byte[20 + frameBytes];

		static void SendFrame(Stream stream, byte[] payload, ref uint timestamp) {
			lock (frame) {
				System.Array.Clear(frame, 0, 20);
				frame[0] = 0x80;
				frame[1] = 0x08;
				int length = 16 + frameBytes;
				frame[2] = (byte)(length >> 8);
				frame[3] = (byte)length;
				frame[8] = (byte)(timestamp >> 24);
				frame[9] = (byte)(timestamp >> 16);
				frame[10] = (byte)(timestamp >> 8);
				frame[11] = (byte)timestamp;
				Buffer.BlockCopy(payload, 0, frame, 20, frameBytes);
				stream.Write(frame, 0, frame.Length);
			}
			timestamp += frameBytes;
		}

		/// <summary>reads an HTTP answer: its head, and its body (Content-Length bytes, or to the end)</summary>
		static void ReadHttp(Stream stream, out string head, out string body, bool toEnd) {
			var data = new MemoryStream();
			var buffer = new byte[4096];
			int headEnd = -1;
			while (headEnd < 0) {
				int n = stream.Read(buffer, 0, buffer.Length);
				if (n <= 0) {
					break;
				}
				data.Write(buffer, 0, n);
				headEnd = IndexOf(data.GetBuffer(), (int)data.Length, "\r\n\r\n");
			}
			var all = Encoding.ASCII.GetString(data.GetBuffer(), 0, (int)data.Length);
			if (headEnd < 0) {
				head = all;
				body = "";
				return;
			}
			head = all.Substring(0, headEnd);
			int contentLength = -1;
			foreach (var line in head.Split(new[] { "\r\n" }, StringSplitOptions.None)) {
				if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) {
					Int32.TryParse(line.Substring(15).Trim(), out contentLength);
				}
			}
			int bodyStart = headEnd + 4;
			while ((contentLength >= 0 && data.Length - bodyStart < contentLength) || (contentLength < 0 && toEnd)) {
				int n;
				try {
					n = stream.Read(buffer, 0, buffer.Length);
				} catch (IOException) {
					break;
				}
				if (n <= 0) {
					break;
				}
				data.Write(buffer, 0, n);
			}
			body = Encoding.ASCII.GetString(data.GetBuffer(), bodyStart, (int)data.Length - bodyStart);
		}

		static int IndexOf(byte[] data, int length, string text) {
			for (int i = 0; i + text.Length <= length; ++i) {
				int j = 0;
				while (j < text.Length && data[i + j] == text[j]) {
					++j;
				}
				if (j == text.Length) {
					return i;
				}
			}
			return -1;
		}

		/// <summary>ITU-T G.711 A-law of a 16-bit sample (the 16-bit segment table: silence is 0xD5)</summary>
		static readonly int[] segmentEnds = { 0xFF, 0x1FF, 0x3FF, 0x7FF, 0xFFF, 0x1FFF, 0x3FFF, 0x7FFF };

		static byte ALaw(short sample) {
			int pcm = sample;
			int mask;
			if (pcm >= 0) {
				mask = 0xD5;
			} else {
				mask = 0x55;
				pcm = -pcm - 8;
			}
			int segment = 0;
			while (segment < 8 && pcm > segmentEnds[segment]) {
				++segment;
			}
			if (segment >= 8) {
				return (byte)(0x7F ^ mask);
			}
			int value = segment << 4;
			value |= segment < 2 ? (pcm >> 4) & 0x0F : (pcm >> (segment + 3)) & 0x0F;
			return (byte)(value ^ mask);
		}

		/// <summary>the default microphone, as 16-bit mono at the given rate, in blocks of the given size</summary>
		sealed class Microphone : IDisposable {
			const int blockCount = 8;
			//(WAVEHDR: pointer, length, recorded, user pointer, flags, ...)
			static readonly int headerSize = IntPtr.Size == 8 ? 48 : 32;
			static readonly int lengthOffset = IntPtr.Size;
			static readonly int recordedOffset = IntPtr.Size + 4;
			static readonly int flagsOffset = IntPtr.Size == 8 ? 24 : 16;
			const int WHDR_DONE = 1;

			IntPtr wave;
			readonly IntPtr[] headers = new IntPtr[blockCount];
			readonly IntPtr[] data = new IntPtr[blockCount];
			readonly int blockBytes;
			int next;

			public Microphone(int rate, int samples) {
				blockBytes = samples * 2;
				var format = new WaveFormat {
					formatTag = 1, channels = 1, samplesPerSec = rate, bitsPerSample = 16,
					blockAlign = 2, avgBytesPerSec = rate * 2
				};
				int result = waveInOpen(out wave, -1, ref format, IntPtr.Zero, IntPtr.Zero, 0);
				if (result != 0) {
					wave = IntPtr.Zero;
					throw new Exception(result == 2 ? "no microphone found" : "the microphone couldn't be opened (" + result + ")");
				}
				for (int i = 0; i < blockCount; ++i) {
					data[i] = Marshal.AllocHGlobal(blockBytes);
					headers[i] = Marshal.AllocHGlobal(headerSize);
					for (int b = 0; b < headerSize; ++b) {
						Marshal.WriteByte(headers[i], b, 0);
					}
					Marshal.WriteIntPtr(headers[i], 0, data[i]);
					Marshal.WriteInt32(headers[i], lengthOffset, blockBytes);
					waveInPrepareHeader(wave, headers[i], headerSize);
					waveInAddBuffer(wave, headers[i], headerSize);
				}
			}

			public void Start() {
				waveInStart(wave);
			}

			public void Stop() {
				waveInReset(wave);
			}

			/// <summary>the next recorded block, if one is ready</summary>
			public bool Read(short[] samples) {
				var header = headers[next];
				if ((Marshal.ReadInt32(header, flagsOffset) & WHDR_DONE) == 0) {
					return false;
				}
				int recorded = Marshal.ReadInt32(header, recordedOffset);
				Marshal.Copy(data[next], samples, 0, Math.Min(samples.Length, recorded / 2));
				for (int i = recorded / 2; i < samples.Length; ++i) {
					samples[i] = 0;
				}
				waveInUnprepareHeader(wave, header, headerSize);
				Marshal.WriteInt32(header, flagsOffset, 0);
				waveInPrepareHeader(wave, header, headerSize);
				waveInAddBuffer(wave, header, headerSize);
				next = (next + 1) % blockCount;
				return true;
			}

			public void Dispose() {
				if (wave != IntPtr.Zero) {
					waveInReset(wave);
					for (int i = 0; i < blockCount; ++i) {
						waveInUnprepareHeader(wave, headers[i], headerSize);
					}
					waveInClose(wave);
					wave = IntPtr.Zero;
				}
				for (int i = 0; i < blockCount; ++i) {
					if (headers[i] != IntPtr.Zero) {
						Marshal.FreeHGlobal(headers[i]);
						headers[i] = IntPtr.Zero;
					}
					if (data[i] != IntPtr.Zero) {
						Marshal.FreeHGlobal(data[i]);
						data[i] = IntPtr.Zero;
					}
				}
			}

			[StructLayout(LayoutKind.Sequential, Pack = 2)]
			struct WaveFormat {
				public short formatTag;
				public short channels;
				public int samplesPerSec;
				public int avgBytesPerSec;
				public short blockAlign;
				public short bitsPerSample;
				public short size;
			}

			[DllImport("winmm.dll")]
			static extern int waveInOpen(out IntPtr handle, int deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
			[DllImport("winmm.dll")]
			static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, int size);
			[DllImport("winmm.dll")]
			static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, int size);
			[DllImport("winmm.dll")]
			static extern int waveInAddBuffer(IntPtr handle, IntPtr header, int size);
			[DllImport("winmm.dll")]
			static extern int waveInStart(IntPtr handle);
			[DllImport("winmm.dll")]
			static extern int waveInReset(IntPtr handle);
			[DllImport("winmm.dll")]
			static extern int waveInClose(IntPtr handle);
		}
	}
}
