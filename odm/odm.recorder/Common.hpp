#pragma once

// Shared pieces of the recorder: text conversion, its folder and log, the settings file and DPAPI.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <string>
#include <vector>
#include <mutex>
#include <cstdarg>

namespace recorder{

	std::string Utf8(const std::wstring& text);
	std::wstring Wide(const std::string& text);

	///<summary>C:\ProgramData\ODM Recorder (created, readable only by SYSTEM and Administrators: the
	///settings hold the camera passwords, encrypted for this computer)</summary>
	std::wstring DataFolder();

	///<summary>the recorder's log, recorder.log in the data folder (and the console when run as a
	///program), started over at 5 MB with the previous one kept as recorder.1.log</summary>
	void Log(const wchar_t* camera, const char* format, ...);
	void LogToConsole(bool on);

	///<summary>a password encrypted for this computer (DPAPI, machine scope), as base64 - the
	///settings file's form; "" stays ""</summary>
	std::string Unprotect(const std::wstring& base64);
	std::wstring Protect(const std::string& password);

	struct CameraSettings{
		std::wstring id;			//(the settings section, "camera:<id>")
		std::wstring name;
		std::wstring folder;		//(its folder under the recordings folder: kept when the camera is renamed)
		std::string rtsp;			//(UTF-8, no credentials in it)
		std::string user;
		std::string password;		//(decrypted)
		bool tcp;
		bool enabled;
		int keepDays;
		std::wstring Signature() const;		//(what, when changed, restarts its recording)
	};

	struct Settings{
		std::wstring recordingsFolder;
		std::string nasUser;
		std::string nasPassword;	//(decrypted)
		int minFreePercent;
		int segmentMinutes;
		std::vector<CameraSettings> cameras;
		std::wstring StorageSignature() const;
	};

	///<summary>recorder.ini in the data folder (UTF-16, written by ODM)</summary>
	std::wstring SettingsPath();
	Settings ReadSettings();
	FILETIME SettingsWriteTime();
}
