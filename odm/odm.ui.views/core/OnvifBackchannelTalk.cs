using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace odm.ui.core {
	/// <summary>
	/// Push-to-talk over the ONVIF audio backchannel (ONVIF Streaming Specification, "Back
	/// channel connection"): DESCRIBE with "Require: www.onvif.org/ver20/backchannel" makes a
	/// camera that has one list an extra audio track marked a=sendonly; that track is SET UP and
	/// PLAYed (interleaved in the RTSP connection) and the client sends RTP on it. G.711 mu-law
	/// and A-law (any rate) and L16 mono are sent; other formats aren't.
	/// </summary>
	public sealed class OnvifBackchannelTalk : TalkSession {
		public const string Require = "www.onvif.org/ver20/backchannel";

		readonly string url;				//(the stream's address, without credentials)
		readonly string user, password;
		readonly string camera;				//(host:port, for the log)
		readonly Backchannel offer;

		/// <summary>the backchannel track a camera offers, and the format chosen for it</summary>
		public sealed class Backchannel {
			public string Control;			//(the track's address)
			public int PayloadType;
			public string Encoding;			//(PCMU, PCMA or L16)
			public int Rate;
			public string Description {
				get {
					var name = Encoding == "PCMU" ? "G.711 µ-law" : Encoding == "PCMA" ? "G.711 A-law" : "L16";
					return name + " " + (Rate % 1000 == 0 ? (Rate / 1000).ToString() : (Rate / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)) + " kHz";
				}
			}
		}

		OnvifBackchannelTalk(string url, string user, string password, Backchannel offer) {
			this.url = url;
			this.user = user;
			this.password = password;
			this.offer = offer;
			camera = CameraOf(url);
		}

		public override string Description { get { return "ONVIF backchannel, " + offer.Description; } }

		/// <summary>asks the camera for its backchannel: a talk session for it, or null and why not</summary>
		public static OnvifBackchannelTalk Probe(string streamUrl, string user, string password, out string whyNot) {
			var url = WithoutCredentials(streamUrl);
			try {
				using (var rtsp = new RtspConnection(url, user, password)) {
					var answer = rtsp.Request("DESCRIBE", url, "Accept: application/sdp\r\nRequire: " + Require + "\r\n");
					if (answer.Status != 200) {
						whyNot = answer.Status == 551 || answer.Status == 400 || answer.Status == 501 ? "the camera has no ONVIF audio backchannel (" + answer.StatusLine + ")" :
							answer.Status == 401 ? "the camera refused the login" : "the camera answered " + answer.StatusLine;
						return null;
					}
					string unsupported;
					var offer = ChooseBackchannel(answer.Body, answer.Header("Content-Base") ?? url, out unsupported);
					if (offer == null) {
						whyNot = unsupported ?? "the camera has no ONVIF audio backchannel";
						return null;
					}
					whyNot = null;
					return new OnvifBackchannelTalk(url, user, password, offer);
				}
			} catch (Exception err) {
				whyNot = "couldn't ask the camera (" + err.Message + ")";
				return null;
			}
		}

		/// <summary>the backchannel in an SDP (the audio track marked a=sendonly) and a format we can send,
		/// else null (and why, when there is a backchannel in formats we can't send)</summary>
		public static Backchannel ChooseBackchannel(string sdp, string baseUrl, out string unsupported) {
			unsupported = null;
			var sections = new List<List<string>>();
			string sessionControl = null;
			foreach (var raw in sdp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)) {
				var line = raw.Trim();
				if (line.StartsWith("m=")) {
					sections.Add(new List<string>());
				}
				if (sections.Count > 0) {
					sections[sections.Count - 1].Add(line);
				} else if (line.StartsWith("a=control:")) {
					sessionControl = line.Substring(10).Trim();
				}
			}
			if (sessionControl != null && sessionControl != "*") {
				baseUrl = Resolve(baseUrl, sessionControl);
			}
			foreach (var section in sections) {
				var m = section[0].Substring(2).Split(' ');
				if (m.Length < 4 || m[0] != "audio" || !section.Contains("a=sendonly")) {
					continue;
				}
				var maps = new Dictionary<int, string>();		//(payload type -> "name/rate[/channels]")
				string control = null;
				foreach (var line in section) {
					if (line.StartsWith("a=rtpmap:")) {
						var parts = line.Substring(9).Split(new[] { ' ' }, 2);
						int pt;
						if (parts.Length == 2 && Int32.TryParse(parts[0], out pt)) {
							maps[pt] = parts[1].Trim();
						}
					} else if (line.StartsWith("a=control:")) {
						control = line.Substring(10).Trim();
					}
				}
				Backchannel best = null;
				var offered = new List<string>();
				for (int i = 3; i < m.Length; ++i) {
					int pt;
					if (!Int32.TryParse(m[i], out pt)) {
						continue;
					}
					string map;
					if (!maps.TryGetValue(pt, out map)) {
						map = pt == 0 ? "PCMU/8000" : pt == 8 ? "PCMA/8000" : pt == 11 ? "L16/44100/1" : "payload " + pt;
					}
					offered.Add(map);
					var fields = map.Split('/');
					int rate;
					if (fields.Length < 2 || !Int32.TryParse(fields[1], out rate) || rate < 4000 || rate > 48000) {
						continue;
					}
					var name = fields[0].ToUpperInvariant();
					int channels = 1;
					if (fields.Length > 2 && !Int32.TryParse(fields[2], out channels)) {
						channels = 0;
					}
					if (channels != 1 || (name != "PCMA" && name != "PCMU" && name != "L16")) {
						continue;
					}
					var candidate = new Backchannel { PayloadType = pt, Encoding = name, Rate = rate };
					//(G.711 first - every camera decodes it - and the lowest rate of it; else L16)
					if (best == null || Rank(candidate) < Rank(best)) {
						best = candidate;
					}
				}
				if (best == null) {
					unsupported = "the camera's backchannel takes only " + String.Join(", ", offered) + ", which ODM can't send";
					continue;
				}
				best.Control = control == null || control == "*" ? baseUrl : Resolve(baseUrl, control);
				unsupported = null;
				return best;
			}
			return null;
		}

		static int Rank(Backchannel b) {
			return (b.Encoding == "L16" ? 1000000 : b.Encoding == "PCMA" ? 0 : 1) + b.Rate;
		}

		static string Resolve(string baseUrl, string control) {
			if (control.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || control.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)) {
				return control;
			}
			return baseUrl.TrimEnd('/') + "/" + control.TrimStart('/');
		}

		static string WithoutCredentials(string url) {
			try {
				var uri = new Uri(url);
				if (String.IsNullOrEmpty(uri.UserInfo)) {
					return url;
				}
				var at = url.IndexOf('@', url.IndexOf("://") + 3);
				return url.Substring(0, url.IndexOf("://") + 3) + url.Substring(at + 1);
			} catch (Exception) {
				return url;
			}
		}

		static string CameraOf(string url) {
			try {
				var uri = new Uri(url);
				return uri.Host + ":" + (uri.Port > 0 ? uri.Port : 554);
			} catch (Exception) {
				return "?";
			}
		}

		protected override void Talk() {
			using (var rtsp = new RtspConnection(url, user, password)) {
				Track(rtsp);
				var requireHeader = "Require: " + Require + "\r\n";
				var described = rtsp.Request("DESCRIBE", url, "Accept: application/sdp\r\n" + requireHeader);
				if (described.Status != 200) {
					throw new Exception("the camera answered DESCRIBE with " + described.StatusLine);
				}
				string unsupported;
				var contentBase = described.Header("Content-Base") ?? url;
				var track = ChooseBackchannel(described.Body, contentBase, out unsupported);
				if (track == null) {
					throw new Exception(unsupported ?? "the camera no longer offers a backchannel");
				}
				var setup = rtsp.Request("SETUP", track.Control, "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n" + requireHeader);
				if (setup.Status != 200) {
					throw new Exception("the camera answered SETUP with " + setup.StatusLine);
				}
				var sessionHeader = setup.Header("Session") ?? "";
				var session = sessionHeader.Split(';')[0].Trim();
				int timeout = 60;
				foreach (var part in sessionHeader.Split(';')) {
					var p = part.Trim();
					if (p.StartsWith("timeout=", StringComparison.OrdinalIgnoreCase)) {
						Int32.TryParse(p.Substring(8), out timeout);
					}
				}
				int channel = 0;
				var transport = setup.Header("Transport") ?? "";
				var interleaved = transport.IndexOf("interleaved=", StringComparison.OrdinalIgnoreCase);
				if (interleaved >= 0) {
					var value = transport.Substring(interleaved + 12).Split(';', '-')[0];
					Int32.TryParse(value, out channel);
				}
				var sessionLine = "Session: " + session + "\r\n";
				var playUrl = contentBase.TrimEnd('/');
				var play = rtsp.Request("PLAY", playUrl, sessionLine + requireHeader);
				if (play.Status != 200) {
					throw new Exception("the camera answered PLAY with " + play.StatusLine);
				}
				TalkLog.Write(camera, "backchannel open: " + track.Description + " (payload " + track.PayloadType + ", channel " + channel + ")");
				rtsp.StartDraining();				//(whatever the camera sends now is read and dropped)

				int samples = track.Rate / 50;		//(20 ms)
				using (var source = AudioSource(track.Rate, samples)) {
					OnConnected();
					var pcm = new short[samples];
					var packet = new RtpPacketizer(track, channel);
					var keepAlive = DateTime.UtcNow.AddSeconds(Math.Max(5, timeout / 2));
					source.Start();
					while (!StopRequested) {
						if (DateTime.UtcNow > keepAlive) {
							rtsp.Send("GET_PARAMETER", playUrl, sessionLine);
							keepAlive = DateTime.UtcNow.AddSeconds(Math.Max(5, timeout / 2));
						}
						if (!source.Read(pcm)) {
							Thread.Sleep(5);
							continue;
						}
						rtsp.Write(packet.Build(pcm));
					}
					source.Stop();
				}
				try {
					rtsp.Send("TEARDOWN", playUrl, sessionLine);
					Thread.Sleep(200);
				} catch (Exception) {
				}
				TalkLog.Write(camera, "backchannel closed");
			}
		}

		/// <summary>RTP packets for the backchannel, interleaved in the RTSP connection ($, channel, length)</summary>
		public sealed class RtpPacketizer {
			readonly Backchannel track;
			readonly int channel;
			readonly uint ssrc;
			ushort sequence;
			uint timestamp;
			bool first = true;

			public RtpPacketizer(Backchannel track, int channel) {
				this.track = track;
				this.channel = channel;
				var random = new Random();
				ssrc = (uint)random.Next();
				sequence = (ushort)random.Next(65536);
				timestamp = (uint)random.Next();
			}

			public byte[] Build(short[] pcm) {
				int payloadSize = track.Encoding == "L16" ? pcm.Length * 2 : pcm.Length;
				var packet = new byte[4 + 12 + payloadSize];
				packet[0] = (byte)'$';
				packet[1] = (byte)channel;
				packet[2] = (byte)((12 + payloadSize) >> 8);
				packet[3] = (byte)(12 + payloadSize);
				packet[4] = 0x80;									//(RTP version 2)
				packet[5] = (byte)((first ? 0x80 : 0) | track.PayloadType);	//(marker on the first: talk starts)
				packet[6] = (byte)(sequence >> 8);
				packet[7] = (byte)sequence;
				packet[8] = (byte)(timestamp >> 24);
				packet[9] = (byte)(timestamp >> 16);
				packet[10] = (byte)(timestamp >> 8);
				packet[11] = (byte)timestamp;
				packet[12] = (byte)(ssrc >> 24);
				packet[13] = (byte)(ssrc >> 16);
				packet[14] = (byte)(ssrc >> 8);
				packet[15] = (byte)ssrc;
				int at = 16;
				for (int i = 0; i < pcm.Length; ++i) {
					if (track.Encoding == "PCMA") {
						packet[at++] = G711.ALaw(pcm[i]);
					} else if (track.Encoding == "PCMU") {
						packet[at++] = G711.MuLaw(pcm[i]);
					} else {
						packet[at++] = (byte)(pcm[i] >> 8);		//(L16: big-endian)
						packet[at++] = (byte)pcm[i];
					}
				}
				first = false;
				++sequence;
				timestamp += (uint)pcm.Length;
				return packet;
			}
		}

		/// <summary>an RTSP connection over TCP, with Basic or Digest authentication</summary>
		public sealed class RtspConnection : IDisposable {
			readonly TcpClient client;
			readonly Stream stream;
			readonly string user, password;
			readonly object writing = new object();
			int cseq;
			string challenge;			//(the WWW-Authenticate the camera last sent)
			Thread drain;

			public sealed class Answer {
				public int Status;
				public string StatusLine = "";
				public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				public string Body = "";
				public string Header(string name) {
					string value;
					return Headers.TryGetValue(name, out value) ? value : null;
				}
			}

			public RtspConnection(string url, string user, string password) {
				this.user = user ?? "";
				this.password = password ?? "";
				var uri = new Uri(url);
				client = new TcpClient();
				var connecting = client.BeginConnect(uri.Host, uri.Port > 0 ? uri.Port : 554, null, null);
				if (!connecting.AsyncWaitHandle.WaitOne(6000)) {
					client.Close();
					throw new TimeoutException("no answer from " + uri.Host);
				}
				client.EndConnect(connecting);
				client.NoDelay = true;
				client.ReceiveTimeout = 8000;
				client.SendTimeout = 8000;
				stream = client.GetStream();
			}

			/// <summary>sends a request and reads its answer (once more with the credentials after a 401)</summary>
			public Answer Request(string method, string url, string headers) {
				var answer = Exchange(method, url, headers);
				if (answer.Status == 401 && answer.Header("WWW-Authenticate") != null && user.Length > 0) {
					challenge = answer.Header("WWW-Authenticate");
					answer = Exchange(method, url, headers);
				}
				return answer;
			}

			/// <summary>sends a request without waiting for its answer (while draining)</summary>
			public void Send(string method, string url, string headers) {
				var request = BuildRequest(method, url, headers);
				Write(Encoding.ASCII.GetBytes(request));
			}

			public void Write(byte[] data) {
				lock (writing) {
					stream.Write(data, 0, data.Length);
				}
			}

			/// <summary>from now on everything the camera sends is read and dropped (its RTCP, keep-alive answers)</summary>
			public void StartDraining() {
				drain = new Thread(() => {
					var buffer = new byte[4096];
					try {
						client.ReceiveTimeout = 0;
						while (stream.Read(buffer, 0, buffer.Length) > 0) {
						}
					} catch (Exception) {
					}
				}) { IsBackground = true, Name = "RTSP drain" };
				drain.Start();
			}

			Answer Exchange(string method, string url, string headers) {
				Send(method, url, headers);
				return ReadAnswer();
			}

			string BuildRequest(string method, string url, string headers) {
				var request = new StringBuilder();
				request.Append(method).Append(' ').Append(url).Append(" RTSP/1.0\r\n");
				request.Append("CSeq: ").Append(++cseq).Append("\r\n");
				request.Append("User-Agent: ONVIF Device Manager\r\n");
				var authorization = Authorization(method, url);
				if (authorization != null) {
					request.Append("Authorization: ").Append(authorization).Append("\r\n");
				}
				request.Append(headers).Append("\r\n");
				return request.ToString();
			}

			string Authorization(string method, string url) {
				if (challenge == null) {
					return null;
				}
				if (challenge.StartsWith("Basic", StringComparison.OrdinalIgnoreCase)) {
					return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));
				}
				var fields = DigestFields(challenge);
				string realm, nonce, qop, opaque;
				fields.TryGetValue("realm", out realm);
				fields.TryGetValue("nonce", out nonce);
				fields.TryGetValue("qop", out qop);
				fields.TryGetValue("opaque", out opaque);
				var ha1 = Md5(user + ":" + realm + ":" + password);
				var ha2 = Md5(method + ":" + url);
				string header;
				if (qop != null && System.Array.Exists(qop.Split(','), q => q.Trim() == "auth")) {
					var nc = cseq.ToString("x8");
					var cnonce = Guid.NewGuid().ToString("N").Substring(0, 16);
					var response = Md5(ha1 + ":" + nonce + ":" + nc + ":" + cnonce + ":auth:" + ha2);
					header = String.Format("Digest username=\"{0}\", realm=\"{1}\", nonce=\"{2}\", uri=\"{3}\", response=\"{4}\", qop=auth, nc={5}, cnonce=\"{6}\"",
						user, realm, nonce, url, response, nc, cnonce);
				} else {
					var response = Md5(ha1 + ":" + nonce + ":" + ha2);
					header = String.Format("Digest username=\"{0}\", realm=\"{1}\", nonce=\"{2}\", uri=\"{3}\", response=\"{4}\"",
						user, realm, nonce, url, response);
				}
				if (opaque != null) {
					header += ", opaque=\"" + opaque + "\"";
				}
				return header;
			}

			public static Dictionary<string, string> DigestFields(string challenge) {
				var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				var text = challenge.Substring(challenge.IndexOf(' ') + 1);
				int i = 0;
				while (i < text.Length) {
					while (i < text.Length && (text[i] == ' ' || text[i] == ',')) {
						++i;
					}
					int eq = text.IndexOf('=', i);
					if (eq < 0) {
						break;
					}
					var key = text.Substring(i, eq - i).Trim();
					i = eq + 1;
					string value;
					if (i < text.Length && text[i] == '"') {
						int close = text.IndexOf('"', i + 1);
						if (close < 0) {
							close = text.Length;
						}
						value = text.Substring(i + 1, close - i - 1);
						i = close + 1;
					} else {
						int comma = text.IndexOf(',', i);
						if (comma < 0) {
							comma = text.Length;
						}
						value = text.Substring(i, comma - i).Trim();
						i = comma;
					}
					fields[key] = value;
				}
				return fields;
			}

			static string Md5(string text) {
				using (var md5 = MD5.Create()) {
					var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
					var hex = new StringBuilder();
					foreach (var b in hash) {
						hex.Append(b.ToString("x2"));
					}
					return hex.ToString();
				}
			}

			/// <summary>the next RTSP answer (skipping interleaved $ packets before it)</summary>
			Answer ReadAnswer() {
				var line = new StringBuilder();
				var head = new List<string>();
				while (true) {
					int b = stream.ReadByte();
					if (b < 0) {
						throw new IOException("the camera closed the connection");
					}
					if (b == '$' && line.Length == 0 && head.Count == 0) {
						stream.ReadByte();
						int high = stream.ReadByte(), low = stream.ReadByte();
						if (low < 0) {
							throw new IOException("the camera closed the connection");
						}
						for (int n = (high << 8) | low; n > 0; --n) {
							stream.ReadByte();
						}
						continue;
					}
					if (b == '\n') {
						var text = line.ToString().TrimEnd('\r');
						line.Clear();
						if (text.Length == 0) {
							if (head.Count == 0) {
								continue;
							}
							break;
						}
						head.Add(text);
					} else {
						line.Append((char)b);
					}
				}
				var answer = new Answer { StatusLine = head[0] };
				var status = head[0].Split(' ');
				if (status.Length > 1) {
					Int32.TryParse(status[1], out answer.Status);
				}
				for (int i = 1; i < head.Count; ++i) {
					var colon = head[i].IndexOf(':');
					if (colon > 0) {
						answer.Headers[head[i].Substring(0, colon).Trim()] = head[i].Substring(colon + 1).Trim();
					}
				}
				int length;
				if (Int32.TryParse(answer.Header("Content-Length") ?? "0", out length) && length > 0) {
					var body = new byte[length];
					int read = 0;
					while (read < length) {
						int n = stream.Read(body, read, length - read);
						if (n <= 0) {
							break;
						}
						read += n;
					}
					answer.Body = Encoding.UTF8.GetString(body, 0, read);
				}
				return answer;
			}

			public void Dispose() {
				try {
					client.Close();
				} catch (Exception) {
				}
			}
		}
	}
}
