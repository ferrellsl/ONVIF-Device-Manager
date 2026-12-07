#pragma once

#include "Common.hpp"
#include "RecorderPolicy.hpp"

#include <atomic>
#include <thread>
#include <condition_variable>

struct AVFormatContext;
struct AVPacket;

namespace recorder{

	///<summary>where the recordings go: the recordings folder, logged in to when it is on a NAS</summary>
	class Storage{
	public:
		void Configure(const Settings& settings);
		///<summary>whether the folder can be written now (connecting to the share first if needed);
		///at most one try every 30 s after a failure</summary>
		bool Available();
		///<summary>a write failed: unavailable for the next 30 s</summary>
		void Failed();
		std::wstring Folder();
		std::wstring Problem();
	private:
		bool Connect();
		std::mutex lock;
		std::wstring folder;
		std::string nasUser, nasPassword;
		bool ok = false;
		ULONGLONG retryAt = 0;
		std::wstring problem;
	};

	///<summary>what a camera's recording is doing, for status.ini</summary>
	struct CameraStatus{
		std::wstring state;			//(recording, connecting, reconnecting, wrong password, storage unavailable, error)
		std::wstring file;
		std::wstring error;
		int64_t since = 0;			//(UTC, when the state began)
	};

	///<summary>records one camera: copies its stream, unchanged, into a file per segment, and opens it
	///again when it stalls or ends (the same backoff as the player); stops on wrong credentials</summary>
	class CameraRecorder{
	public:
		CameraRecorder(const CameraSettings& camera, Storage* storage, int segmentMinutes);
		~CameraRecorder();
		void Start();
		void Stop();				//(and waits for the thread)
		CameraStatus Status();
		const CameraSettings& Camera() const { return camera; }
		///<summary>the file being written ("" when none): kept away from clean-up</summary>
		std::wstring CurrentFile();
	private:
		void Run();
		bool Open();
		void CloseInput();
		bool OpenSegment(const AVPacket* keyFrame);
		void CloseSegment();
		bool Write(AVPacket* packet);
		void SetState(const wchar_t* state, const std::wstring& error = L"");
		bool Wait(int seconds);		//(false: stopping)

		CameraSettings camera;
		Storage* storage;
		int segmentSeconds;
		std::thread thread;
		std::atomic<bool> stopping{ false };
		std::mutex waitLock;
		std::condition_variable waitSignal;
		std::mutex statusLock;
		CameraStatus status;

		// the input
		AVFormatContext* input = nullptr;
		int videoIn = -1, audioIn = -1;
		int openError = 0;
		struct Watch{
			CameraRecorder* self;
			ULONGLONG openDeadline;		//(0: not opening)
			bool reading;
			ULONGLONG lastVideo;
			bool stalled;
		}watch = {};
		std::vector<uint8_t> videoExtradata;	//(from the stream, or taken from its first key frame)
		AVPacket* heldKeyFrame = nullptr;		//(a key frame that came before the stream's clock)

		// the file being written
		AVFormatContext* output = nullptr;
		int videoOut = -1, audioOut = -1;
		int64_t videoStart = 0;			//(the first video timestamp in the file, in the input's time base)
		int64_t lastDts[2] = {};
		bool hasDts[2] = {};
		policy::Moment fileStart = {};
		ULONGLONG fileStartTick = 0;
		std::wstring filePath;
		std::wstring fileDay;
	};
}
