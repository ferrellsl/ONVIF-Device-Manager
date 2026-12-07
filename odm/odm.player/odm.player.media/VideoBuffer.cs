using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Runtime.Serialization;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Threading;
using utils;

namespace odm.player {
	public class MappedData {
		public MappedData(IntPtr handle) { 
			signalPtr = handle;
			infoPtr = handle + VideoBuffer.INFO_OFFSET;
			audioInfoPtr = handle + VideoBuffer.AUDIO_INFO_OFFSET;
			audioVolumePtr = handle + VideoBuffer.AUDIO_VOLUME_OFFSET;
			audioMutedPtr = handle + VideoBuffer.AUDIO_MUTED_OFFSET;
			playbackPtr = handle + VideoBuffer.PLAYBACK_OFFSET;
			scan0Ptr = handle + VideoBuffer.EXTRA_DATA_SIZE;
		}
		public readonly IntPtr signalPtr;
		public readonly IntPtr infoPtr;
		public readonly IntPtr scan0Ptr;
		public readonly IntPtr audioInfoPtr;
		public readonly IntPtr audioVolumePtr;
		public readonly IntPtr audioMutedPtr;
		/// <summary>playing recordings: the UI's commands and the player's position (the player's PlaybackBlock)</summary>
		public readonly IntPtr playbackPtr;
		/// <summary>recordings: paused (set by the UI)</summary>
		public bool playbackPaused {
			get { return Marshal.ReadInt32(playbackPtr, 0) != 0; }
			set { Marshal.WriteInt32(playbackPtr, 0, value ? 1 : 0); }
		}
		/// <summary>recordings: the speed in percent, 25-1600 (set by the UI; sound only at 100)</summary>
		public int playbackSpeed {
			get { return Marshal.ReadInt32(playbackPtr, 4); }
			set { Marshal.WriteInt32(playbackPtr, 4, value); }
		}
		/// <summary>recordings: shows the next frame while paused</summary>
		public void PlaybackStep() {
			Marshal.WriteInt32(playbackPtr, 8, Marshal.ReadInt32(playbackPtr, 8) + 1);
		}
		/// <summary>recordings: goes to a moment (ms since 1970, UTC)</summary>
		public void PlaybackSeek(long utcMs) {
			Marshal.WriteInt64(playbackPtr, 16, utcMs);
			Thread.MemoryBarrier();
			Marshal.WriteInt32(playbackPtr, 12, Marshal.ReadInt32(playbackPtr, 12) + 1);
		}
		/// <summary>recordings: the moment of the picture shown (ms since 1970, UTC; set by the player)</summary>
		public long playbackPosition { get { return Marshal.ReadInt64(playbackPtr, 24); } }
		/// <summary>recordings: 0 loading, 1 playing, 2 paused, 3 past the last recording, 4 none could be opened</summary>
		public int playbackState { get { return Marshal.ReadInt32(playbackPtr, 32); } }
		/// <summary>the stream's audio, from the player: "" until the stream is open, "none" when it has
		/// no audio track, else e.g. "G.711 µ-law  8 kHz"</summary>
		public string audioInfo {
			get {
				var bytes = new byte[VideoBuffer.AUDIO_INFO_SIZE];
				Marshal.Copy(audioInfoPtr, bytes, 0, bytes.Length);
				var end = Array.IndexOf(bytes, (byte)0);
				return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
			}
		}
		/// <summary>the audio's volume, 0-100, for the player</summary>
		public int audioVolume {
			get { return Marshal.ReadByte(audioVolumePtr); }
			set { Marshal.WriteByte(audioVolumePtr, (byte)Math.Max(0, Math.Min(100, value))); }
		}
		/// <summary>whether the player keeps the audio silent</summary>
		public bool audioMuted {
			get { return Marshal.ReadByte(audioMutedPtr) != 0; }
			set { Marshal.WriteByte(audioMutedPtr, (byte)(value ? 1 : 0)); }
		}
		/// <summary>what the player says it is playing, e.g. "H.265  2560x1440" (empty until the first frame)</summary>
		public string info {
			get {
				var bytes = new byte[VideoBuffer.INFO_SIZE];
				Marshal.Copy(infoPtr, bytes, 0, bytes.Length);
				var end = Array.IndexOf(bytes, (byte)0);
				return Encoding.ASCII.GetString(bytes, 0, end < 0 ? bytes.Length : end);
			}
		}
		public byte signal { 
			get {
				return Marshal.ReadByte(signalPtr);
			}
			set {
				Marshal.WriteByte(signalPtr, value);
			}
		}
	}
	[Serializable]
	public class VideoBuffer : IDisposable, IDeserializationCallback {
		public const int BUFFER_PADDING_SIZE = 16;
		//the shared memory starts with this header: byte 0 the new-frame signal, byte 1 the
		//audio volume (0-100) and byte 2 audio muted (nonzero), both set by the UI; from
		//INFO_OFFSET the player's stream description (ASCII, ends with 0), from AUDIO_INFO_OFFSET
		//its audio description (UTF-8, ends with 0) up to byte 128, and from PLAYBACK_OFFSET the
		//block for playing recordings (MappedData.playback*; the player's PlaybackBlock)
		public const int EXTRA_DATA_SIZE = 256;
		public const int AUDIO_VOLUME_OFFSET = 1;
		public const int AUDIO_MUTED_OFFSET = 2;
		public const int INFO_OFFSET = 16;
		public const int INFO_SIZE = 48;
		public const int AUDIO_INFO_OFFSET = INFO_OFFSET + INFO_SIZE;
		public const int AUDIO_INFO_SIZE = 128 - AUDIO_INFO_OFFSET;
		public const int PLAYBACK_OFFSET = 128;
		public VideoBuffer(int width, int height) {
			this.memoryMappedFileName = Guid.NewGuid().ToString();
			this.width = width;
			this.height = height;
			this.pixelFormat = PixFrmt.rgb24;
			this.stride = ((width * pixelFormat.bitsPerPixel + 7) / 8 + 15) & ~15;
		}
		public VideoBuffer(int width, int height, PixFrmt pixFrmt) {
			this.memoryMappedFileName = Guid.NewGuid().ToString();
			this.width = width;
			this.height = height;
			this.pixelFormat = pixFrmt;
			this.stride = ((width * pixelFormat.bitsPerPixel + 7) / 8 + 15) & ~15;
		}
		public VideoBuffer(int width, int height, PixFrmt pixFrmt, int stride) {
			this.memoryMappedFileName = Guid.NewGuid().ToString();
			this.width = width;
			this.height = height;
			this.pixelFormat = pixFrmt;
			this.stride = stride;
		}
		private string memoryMappedFileName;
		[NonSerialized]
		private object sync = new object();
		[NonSerialized]
		private IDisposable<MappedData> mappedData = null;
		[NonSerialized]
		private int refCnt = 0;

		public readonly int height;
		public readonly PixFrmt pixelFormat;
		public int size { get { return height * stride + BUFFER_PADDING_SIZE; } }
		public readonly int stride;
		public readonly int width;

		public IDisposable<MappedData> Lock() {
			lock (sync) {
				if (mappedData == null) {
					var file = MemoryMappedFile.CreateOrOpen(memoryMappedFileName, size + EXTRA_DATA_SIZE);
					try {
						var stream = file.CreateViewStream();
						try {
							var handle = stream.SafeMemoryMappedViewHandle;
							mappedData = DisposableExt.Create(
								new MappedData(handle.DangerousGetHandle()),
								() => {
									stream.Dispose();
									file.Dispose();
								}
							);
						} catch (Exception err) {
							dbg.Error(err);
							stream.Dispose();
						}
					} catch (Exception err) {
						dbg.Error(err);
						file.Dispose();
					}
				}
				++refCnt;
				return DisposableExt.Create<MappedData>(
					mappedData.value,
					() => {
						lock (sync) {
							--refCnt;
							if (refCnt == 0) {
								mappedData.Dispose();
								mappedData = null;
							}
						}
					}
				);
			}
			//lock (sync) {
			//    if (scan0Ptr == null) {
			//        var file = MemoryMappedFile.CreateOrOpen(memoryMappedFileName, size);
			//        try {
			//            var stream = file.CreateViewStream();
			//            try {
			//                var handle = stream.SafeMemoryMappedViewHandle;
			//                scan0Ptr = DisposableExt.Create(
			//                    handle.DangerousGetHandle(),
			//                    () => {
			//                        stream.Dispose();
			//                        file.Dispose();
			//                    }
			//                );
			//            } catch (Exception err) {
			//                dbg.Error(err);
			//                stream.Dispose();
			//            }
			//        } catch (Exception err) {
			//            dbg.Error(err);
			//            file.Dispose();
			//        }
			//    }
			//    ++refCnt;
			//    return DisposableExt.Create<IntPtr>(
			//        scan0Ptr.value,
			//        () => {
			//            lock (sync) {
			//                --refCnt;
			//                if (refCnt == 0) {
			//                    scan0Ptr.Dispose();
			//                    scan0Ptr = null;
			//                }
			//            }
			//        }
			//    );
			//}
		}

		public void Dispose() {
		}
		void IDeserializationCallback.OnDeserialization(object sender) {
			sync = new object();
			refCnt = 0;
			mappedData = null;
		}
	}
}
