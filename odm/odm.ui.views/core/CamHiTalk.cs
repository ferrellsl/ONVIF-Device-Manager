using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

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
	public sealed class CamHiTalk : TalkSession {
		const int rate = 8000;
		const int frameBytes = 160;				//(20 ms)
		const int cushionFrames = 10;			//(200 ms of silence first: the camera's jitter cushion)
		const int settleMilliseconds = 1200;

		readonly string host;
		readonly int port;
		readonly string user, password;

		public CamHiTalk(string host, int port, string user, string password) {
			this.host = host;
			this.port = port;
			this.user = user;
			this.password = password;
		}

		public override string Description { get { return "CamHi talk, G.711 A-law 8 kHz"; } }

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

		protected override void Talk() {
			TcpClient client = null;
			for (int attempt = 1; client == null; ++attempt) {
				if (StopRequested) {
					return;
				}
				string error;
				client = Open(out error);
				if (client == null) {
					if (attempt >= 3 || error.Contains("401")) {
						throw new Exception(error);
					}
					for (int wait = 0; wait < 15 * attempt && !StopRequested; ++wait) {
						Thread.Sleep(100);				//(still closing the last session)
					}
				}
			}
			using (client)
			using (var microphone = AudioSource(rate, frameBytes)) {
				var stream = client.GetStream();
				OnConnected();
				uint timestamp = 0;
				int sent = 0;
				var silence = new byte[frameBytes];
				for (int i = 0; i < frameBytes; ++i) {
					silence[i] = 0xD5;
				}
				var pcm = new short[frameBytes];
				var alaw = new byte[frameBytes];
				try {
					for (int i = 0; i < cushionFrames; ++i, ++sent) {
						SendFrame(stream, silence, ref timestamp);
					}
					microphone.Start();
					while (!StopRequested) {
						if (!microphone.Read(pcm)) {
							Thread.Sleep(5);
							continue;
						}
						for (int i = 0; i < frameBytes; ++i) {
							alaw[i] = G711.ALaw(pcm[i]);
						}
						SendFrame(stream, alaw, ref timestamp);
						++sent;
					}
				} catch (IOException err) {
					TalkLog.Write(host, "CamHi talk: the camera closed the connection after " + sent + " audio frame(s)");
					throw new Exception("the camera closed the talk connection after " + sent + " audio frame(s) (" + err.Message + ")");
				}
				microphone.Stop();
				try {
					client.Client.Shutdown(SocketShutdown.Send);	//(the camera ends its session at once)
				} catch (Exception) {
				}
				for (int wait = 0; wait < settleMilliseconds / 50 && !Aborted; ++wait) {
					Thread.Sleep(50);
				}
			}
		}

		TcpClient Open(out string error) {
			TcpClient client = null;
			try {
				client = Connect(host, port, 6000);
				Track(client);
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
				TalkLog.Write(host, "CamHi talk: " + status + "; " + body.Trim().Replace("\r\n", " | ").Replace("\n", " | "));
				//(the session confirmation: the documented firmware accepts "sessid=n" in the request line or a
				//"Session-ID : n" line; both are sent, and the login, in case older firmware wants another of them)
				Send(stream, "POST http://" + host + "/call_invite.cgi?sessid=" + session + " HTTP/1.1\r\nHost: " + host +
					"\r\nAuthorization: Basic " + Credentials(user, password) + "\r\nSession-ID : " + session + "\r\n\r\n");
				Thread.Sleep(350);
				if (client.Client.Poll(0, SelectMode.SelectRead)) {
					var extra = new byte[2048];
					int n = 0;
					try {
						n = client.Client.Available > 0 ? client.Client.Receive(extra) : 0;
					} catch (SocketException) {
					}
					var said = n > 0 ? Encoding.ASCII.GetString(extra, 0, n).Trim().Replace("\r\n", " | ") : "";
					TalkLog.Write(host, "CamHi talk: the camera " + (n > 0 ? "answered the confirmation: " + said : "closed the session right after the confirmation"));
					if (n <= 0) {
						client.Close();
						error = "the camera ended the talk session as soon as it started (its firmware may not take talk audio this way)";
						return null;
					}
				}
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
	}
}
