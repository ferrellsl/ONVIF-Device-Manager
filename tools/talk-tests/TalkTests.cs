// Tests for ODM's push-to-talk code (odm/odm.ui.views/core: TalkAudio.cs, OnvifBackchannelTalk.cs,
// CamHiTalk.cs), built and run by run.ps1:
//   g711 <file>               writes ALaw and MuLaw of every 16-bit sample (131072 bytes) for check_g711.py
//   sdp                       SDP backchannel parsing cases
//   onvif <url> <user> <pwd>  probes and talks 1.5 s of a 1 kHz tone to a (mock) camera
//   camhi <host> <port> <user> <pwd>  talks 1.5 s of a 1 kHz tone to a (mock) HiChip camera
using System;
using System.IO;
using System.Threading;
using odm.ui.core;

static class TalkTests {
	static int failures;

	static void Check(bool ok, string what) {
		Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
		if (!ok) {
			++failures;
		}
	}

	/// <summary>a 1 kHz tone instead of the microphone, in real time</summary>
	sealed class Tone : IAudioSource {
		readonly int rate, samples;
		long produced;
		DateTime start;
		public Tone(int rate, int samples) { this.rate = rate; this.samples = samples; }
		public void Start() { start = DateTime.UtcNow; }
		public void Stop() { }
		public void Dispose() { }
		public bool Read(short[] block) {
			var due = (long)((DateTime.UtcNow - start).TotalSeconds * rate);
			if (produced + samples > due) {
				return false;
			}
			for (int i = 0; i < samples; ++i, ++produced) {
				block[i] = (short)(12000 * Math.Sin(2 * Math.PI * 1000 * produced / rate));
			}
			return true;
		}
	}

	static int Main(string[] args) {
		TalkSession.AudioSource = (rate, samples) => new Tone(rate, samples);
		switch (args[0]) {
			case "g711": {
					var bytes = new byte[131072];
					for (int s = -32768; s <= 32767; ++s) {
						bytes[s + 32768] = G711.ALaw((short)s);
						bytes[65536 + s + 32768] = G711.MuLaw((short)s);
					}
					File.WriteAllBytes(args[1], bytes);
					return 0;
				}
			case "sdp":
				Sdp();
				break;
			case "onvif":
				Talk(OnvifProbe(args[1], args[2], args[3]));
				break;
			case "camhi":
				Talk(new CamHiTalk(args[1], Int32.Parse(args[2]), args[3], args[4]));
				break;
		}
		Console.WriteLine(failures == 0 ? "PASSED" : failures + " FAILED");
		return failures == 0 ? 0 : 1;
	}

	static ITalkBack OnvifProbe(string url, string user, string password) {
		string whyNot;
		var talk = OnvifBackchannelTalk.Probe(url, user, password, out whyNot);
		Check(talk != null, "probe found the backchannel" + (talk != null ? ": " + talk.Description : ": " + whyNot));
		return talk;
	}

	static void Talk(ITalkBack talk) {
		if (talk == null) {
			return;
		}
		string failure = "(didn't end)";
		var connected = false;
		var ended = new ManualResetEvent(false);
		talk.Connected += () => connected = true;
		talk.Ended += f => { failure = f; ended.Set(); };
		talk.Start();
		Thread.Sleep(1500);
		Check(connected, "the session connected");
		talk.Stop();
		Check(ended.WaitOne(5000), "the session ended after Stop");
		Check(failure == null, "it ended without a failure" + (failure != null ? ": " + failure : ""));
	}

	static void Sdp() {
		string why;
		const string video = "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=x\r\nt=0 0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\na=control:track1\r\n";
		var b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 0\r\na=control:track2\r\na=recvonly\r\n", "rtsp://cam/s", out why);
		Check(b == null && why == null, "no sendonly audio: no backchannel");
		b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 0\r\na=control:track2\r\na=recvonly\r\n" +
			"m=audio 0 RTP/AVP 0 8\r\na=control:track3\r\na=sendonly\r\n", "rtsp://cam/s/", out why);
		Check(b != null && b.Encoding == "PCMA" && b.PayloadType == 8 && b.Rate == 8000 && b.Control == "rtsp://cam/s/track3",
			"static PCMU+PCMA: PCMA chosen, control resolved (" + (b == null ? "null" : b.Encoding + " " + b.Control) + ")");
		b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 97\r\na=rtpmap:97 PCMU/16000\r\na=control:rtsp://other/back\r\na=sendonly\r\n", "rtsp://cam/s", out why);
		Check(b != null && b.Encoding == "PCMU" && b.PayloadType == 97 && b.Rate == 16000 && b.Control == "rtsp://other/back" && b.Description == "G.711 µ-law 16 kHz",
			"dynamic PCMU/16000 with absolute control");
		b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 98\r\na=rtpmap:98 MPEG4-GENERIC/16000/1\r\na=control:back\r\na=sendonly\r\n", "rtsp://cam/s", out why);
		Check(b == null && why != null && why.Contains("MPEG4-GENERIC"), "AAC-only backchannel: refused with the reason (" + why + ")");
		b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 99 0\r\na=rtpmap:99 L16/8000/1\r\na=control:back\r\na=sendonly\r\n", "rtsp://cam/s", out why);
		Check(b != null && b.Encoding == "PCMU", "G.711 preferred over L16");
		b = OnvifBackchannelTalk.ChooseBackchannel(video + "m=audio 0 RTP/AVP 99\r\na=rtpmap:99 L16/8000/2\r\na=control:back\r\na=sendonly\r\n", "rtsp://cam/s", out why);
		Check(b == null, "stereo L16 refused");
		b = OnvifBackchannelTalk.ChooseBackchannel("v=0\r\na=control:rtsp://cam/agg/\r\n" + "m=audio 0 RTP/AVP 0\r\na=control:back\r\na=sendonly\r\n", "rtsp://cam/s", out why);
		Check(b != null && b.Control == "rtsp://cam/agg/back", "session-level control is the base");
		var fields = OnvifBackchannelTalk.RtspConnection.DigestFields("Digest realm=\"r, x\", nonce=\"abc\", qop=\"auth\", stale=FALSE");
		Check(fields["realm"] == "r, x" && fields["nonce"] == "abc" && fields["qop"] == "auth" && fields["stale"] == "FALSE", "Digest challenge parsing");
		var packetizer = new OnvifBackchannelTalk.RtpPacketizer(new OnvifBackchannelTalk.Backchannel { Encoding = "PCMU", PayloadType = 0, Rate = 8000 }, 2);
		var p1 = packetizer.Build(new short[160]);
		var p2 = packetizer.Build(new short[160]);
		int seq1 = (p1[6] << 8) | p1[7], seq2 = (p2[6] << 8) | p2[7];
		uint ts1 = (uint)((p1[8] << 24) | (p1[9] << 16) | (p1[10] << 8) | p1[11]), ts2 = (uint)((p2[8] << 24) | (p2[9] << 16) | (p2[10] << 8) | p2[11]);
		Check(p1.Length == 176 && p1[0] == '$' && p1[1] == 2 && ((p1[2] << 8) | p1[3]) == 172 && p1[4] == 0x80 && p1[5] == 0x80 && p2[5] == 0 &&
			seq2 == ((seq1 + 1) & 0xFFFF) && ts2 - ts1 == 160 && p1[16] == 0xFF, "RTP packet: framing, marker, sequence, timestamp, mu-law silence");
	}
}
