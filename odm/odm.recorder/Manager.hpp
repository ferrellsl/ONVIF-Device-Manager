#pragma once

#include "CameraRecorder.hpp"
#include <map>
#include <memory>

namespace recorder{

	///<summary>runs the recordings the settings ask for: starts and stops cameras when ODM changes
	///recorder.ini, writes status.ini for ODM, and cleans up (names cut-short files, deletes old
	///recordings, keeps the disk from filling)</summary>
	class Manager{
	public:
		void Run(HANDLE stopEvent);
	private:
		void Apply(const Settings& settings);
		void StopAll();
		void WriteStatus();
		void CleanUp();
		Settings settings;
		Storage storage;
		std::map<std::wstring, std::unique_ptr<CameraRecorder>> recorders;
		std::wstring storageSignature;
	};

	///<summary>the length of a Matroska file's recording, in seconds, read from its packets (for a
	///file whose recording was cut short: its name has no end time yet); -1 when it can't be read</summary>
	double RecordedSeconds(const std::wstring& path);
}
