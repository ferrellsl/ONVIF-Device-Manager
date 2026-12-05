using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace odm.ui.core {
	/// <summary>push-to-talk to a camera's speaker, by whatever way the camera takes audio</summary>
	public interface ITalkBack {
		/// <summary>how it talks, for the button's tooltip, e.g. "ONVIF backchannel, G.711 A-law 8 kHz"</summary>
		string Description { get; }
		/// <summary>whether a session (or its closing) is under way</summary>
		bool Busy { get; }
		/// <summary>called (on the talk thread) once the camera has accepted the session</summary>
		event Action Connected;
		/// <summary>called (on the talk thread) when it ends: null when it ended normally, else why it failed</summary>
		event Action<string> Ended;
		/// <summary>starts sending the microphone to the camera, until Stop</summary>
		bool Start();
		/// <summary>ends the session, letting the camera close it properly</summary>
		void Stop();
		/// <summary>ends it at once, dropping its connection (the view is closing)</summary>
		void Abort();
	}

	/// <summary>a talk session on its own thread: Start begins it, Stop asks it to end</summary>
	public abstract class TalkSession : ITalkBack {
		readonly object sync = new object();
		Thread thread;
		volatile bool stopRequested;

		public abstract string Description { get; }
		public bool Busy { get { lock (sync) { return thread != null; } } }
		public event Action Connected;
		public event Action<string> Ended;

		/// <summary>where the audio comes from (rate, samples per block): the default microphone; tests put a tone here</summary>
		public static Func<int, int, IAudioSource> AudioSource = (rate, samples) => new Microphone(rate, samples);

		protected bool StopRequested { get { return stopRequested; } }

		public bool Start() {
			lock (sync) {
				if (thread != null) {
					return false;
				}
				stopRequested = false;
				thread = new Thread(Run) { IsBackground = true, Name = GetType().Name };
				thread.Start();
				return true;
			}
		}

		public void Stop() {
			stopRequested = true;
		}

		IDisposable connection;		//(the session's connection, closed by Abort)

		/// <summary>the session's connection: Abort closes it, ending any wait on it</summary>
		protected void Track(IDisposable connection) {
			lock (sync) {
				this.connection = connection;
			}
			if (stopRequested && aborted) {
				connection.Dispose();
			}
		}

		volatile bool aborted;
		protected bool Aborted { get { return aborted; } }

		public void Abort() {
			aborted = true;
			stopRequested = true;
			IDisposable open;
			lock (sync) {
				open = connection;
				connection = null;
			}
			if (open != null) {
				try {
					open.Dispose();
				} catch (Exception) {
				}
			}
		}

		/// <summary>the session: returns when it is over (StopRequested), throws why it failed</summary>
		protected abstract void Talk();

		protected void OnConnected() {
			var connected = Connected;
			if (connected != null) {
				connected();
			}
		}

		void Run() {
			string failure = null;
			try {
				Talk();
			} catch (Exception err) {
				failure = err.Message;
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
	}

	/// <summary>16-bit mono audio, in blocks</summary>
	public interface IAudioSource : IDisposable {
		void Start();
		void Stop();
		/// <summary>the next block, if one is ready (it doesn't wait)</summary>
		bool Read(short[] samples);
	}

	/// <summary>ITU-T G.711</summary>
	public static class G711 {
		//(as the reference, on 13-bit magnitudes; A-law silence is 0xD5)
		static readonly int[] aLawSegmentEnds = { 0x1F, 0x3F, 0x7F, 0xFF, 0x1FF, 0x3FF, 0x7FF, 0xFFF };

		public static byte ALaw(short sample) {
			int pcm = sample >> 3;
			int mask;
			if (pcm >= 0) {
				mask = 0xD5;
			} else {
				mask = 0x55;
				pcm = -pcm - 1;
			}
			int segment = 0;
			while (segment < 8 && pcm > aLawSegmentEnds[segment]) {
				++segment;
			}
			if (segment >= 8) {
				return (byte)(0x7F ^ mask);
			}
			int value = segment << 4;
			value |= segment < 2 ? (pcm >> 1) & 0x0F : (pcm >> segment) & 0x0F;
			return (byte)(value ^ mask);
		}

		static readonly int[] muLawSegmentEnds = { 0x3F, 0x7F, 0xFF, 0x1FF, 0x3FF, 0x7FF, 0xFFF, 0x1FFF };

		public static byte MuLaw(short sample) {
			//(on 14-bit magnitudes, as in the reference: bias 33 after dropping 2 bits)
			int pcm = sample >> 2;
			int mask;
			if (pcm < 0) {
				pcm = -pcm;
				mask = 0x7F;
			} else {
				mask = 0xFF;
			}
			if (pcm > 8159) {
				pcm = 8159;
			}
			pcm += 33;
			int segment = 0;
			while (segment < 8 && pcm > muLawSegmentEnds[segment]) {
				++segment;
			}
			if (segment >= 8) {
				return (byte)(0x7F ^ mask);
			}
			int value = (segment << 4) | ((pcm >> (segment + 1)) & 0x0F);
			return (byte)(value ^ mask);
		}
	}

	/// <summary>the talk-back log: %LOCALAPPDATA%\Onvif Device Manager\logs\talk.log (no credentials in it)</summary>
	public static class TalkLog {
		static readonly object sync = new object();

		public static void Write(string camera, string text) {
			try {
				var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Onvif Device Manager", "logs");
				Directory.CreateDirectory(dir);
				var file = Path.Combine(dir, "talk.log");
				lock (sync) {
					if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024) {
						File.Copy(file, file + ".1", true);
						File.Delete(file);
					}
					File.AppendAllText(file, String.Format("{0:yyyy-MM-dd HH:mm:ss}  {1,-22} {2}\r\n", DateTime.Now, camera, text), Encoding.UTF8);
				}
			} catch (Exception) {
			}
		}
	}

	/// <summary>the default microphone, as 16-bit mono at the given rate, in blocks of the given size</summary>
	public sealed class Microphone : IAudioSource {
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
