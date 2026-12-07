#pragma once
#include "odm.player.lib/core.h"
#include "odm.player.lib/AudioOutput.hpp"

namespace onvifmp{
	using namespace std;

	///<summary>
	///Plays a camera's RTSP stream with FFmpeg: receives it (over UDP, TCP or
	///tunneled through HTTP), decodes the video (H.265, H.264, MJPEG, MPEG-4)
	///into the video buffer, plays its audio (G.711, G.726, AAC, ...) when the UI unmutes it,
	///and passes the ONVIF metadata stream's packets on
	///</summary>
	class Player{
	public:
		Player();
		~Player();

		///<summary>Setup output for video playback</summary>
		///<param name="videoBuffer">video buffer proposed for rendering of decoded frames</param>
		void SetVideoOutput(shared_ptr<VideoBuffer> videoBuffer);

		///<summary>Setup output metadata stream</summary>
		///<param name="metadataListener">callback to receive metadata</param>
		void SetMetadataOutput(MetadataListener metadataListener);

		///<summary>plays the stream until the session is disposed: when it stalls or ends, it is opened
		///again (after a growing delay), unless the camera refuses the credentials</summary>
		void Run(MediaStreamInfo* mediaStreamInfo, IPlaybackController* playbackController);

		///<summary>a recording to play: its moment (ms since 1970, UTC), length and file</summary>
		struct Recording{
			int64_t startMs;
			int64_t lengthMs;
			string path;					//(UTF-8)
		};


	protected:
		shared_ptr<VideoBuffer> videoBuffer;
		MetadataListener metadataListener;

		AVFormatContext* formatContext;
		AVCodecContext* codecContext;
		AVFrame* frame;
		AVPacket* packet;
		SwsContext* scaleContext;
		int videoStream;
		int audioStream;
		AVCodecContext* audioContext;
		AVFrame* audioFrame;
		SwrContext* resampler;
		int resamplerRate, resamplerFormat, resamplerChannels;	//(the input it was set up for)
		vector<int16_t> audioSamples;		//(resampled audio, interleaved)
		AudioOutput audioOutput;
		string audioDescription;			//(for the log)
		string camera;						//(host:port, for the log)
		// (the camera's real sample rate, measured once audio has played for a while: some send
		// at another rate than they announce)
		ULONGLONG audioPlayingSince;		//(0: not playing)
		ULONGLONG audioMeasureStart;		//(0: not measuring yet)
		long long audioMeasureSamples;
		bool audioMeasured;
		int audioRate;						//(the rate to play at instead of the announced one; 0: as announced)
		ULONGLONG audioLastReport;
		int metadataStream;
		int metadataSeqNum;
		int shownWidth, shownHeight;		//(the size last described in the video buffer's info)
		int openError;						//(why Open last failed: an AVERROR)

		///<summary>plays recordings (the url "odmplay:" + base64 of lines "<start ms> <length ms> <path>"),
		///one after another, at the pace, position and speed the UI sets in the playback block</summary>
		void RunRecordings(const char* url, IPlaybackController* playbackController);
		bool OpenRecording(const Recording& recording);

		static string UrlWithCredentials(const MediaStreamInfo* mediaStreamInfo);
		bool Open(MediaStreamInfo* mediaStreamInfo, AVIOInterruptCB interrupt);
		bool OpenDecoder();
		void Decode(const AVPacket* packet);
		void Render(const AVFrame* frame);
		void Describe(const AVFrame* frame);
		void OpenAudio(int stream);
		void DescribeAudio(const char* text);
		void DecodeAudio(const AVPacket* packet);
		void PlayAudio(const AVFrame* frame, int volume);
		void MeasureAudio(const AVFrame* frame);
		void Cleanup();
	};
}
