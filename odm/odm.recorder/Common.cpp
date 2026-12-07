#include "Common.hpp"
#include "RecorderPolicy.hpp"

#include <wincrypt.h>
#include <sddl.h>
#include <shlobj.h>
#include <cstdio>

#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "shell32.lib")

namespace recorder{
	using namespace std;

	string Utf8(const wstring& text){
		if(text.empty()){
			return string();
		}
		int size = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), (int)text.size(), nullptr, 0, nullptr, nullptr);
		string out(size, '\0');
		WideCharToMultiByte(CP_UTF8, 0, text.c_str(), (int)text.size(), &out[0], size, nullptr, nullptr);
		return out;
	}

	wstring Wide(const string& text){
		if(text.empty()){
			return wstring();
		}
		int size = MultiByteToWideChar(CP_UTF8, 0, text.c_str(), (int)text.size(), nullptr, 0);
		wstring out(size, L'\0');
		MultiByteToWideChar(CP_UTF8, 0, text.c_str(), (int)text.size(), &out[0], size);
		return out;
	}

	wstring DataFolder(){
		static wstring folder;
		static once_flag once;
		call_once(once, []{
			// (for testing without administrator rights: another folder, as it is)
			wchar_t testFolder[MAX_PATH];
			if(GetEnvironmentVariableW(L"ODM_RECORDER_DATA", testFolder, MAX_PATH) > 0){
				folder = testFolder;
				CreateDirectoryW(folder.c_str(), nullptr);
				return;
			}
			PWSTR programData = nullptr;
			if(SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &programData))){
				folder = wstring(programData) + L"\\ODM Recorder";
				CoTaskMemFree(programData);
			}else{
				folder = L"C:\\ProgramData\\ODM Recorder";
			}
			if(GetFileAttributesW(folder.c_str()) == INVALID_FILE_ATTRIBUTES){
				// only SYSTEM and Administrators (protected from inheriting the wider ProgramData rights)
				SECURITY_ATTRIBUTES sa = { sizeof(sa) };
				PSECURITY_DESCRIPTOR sd = nullptr;
				if(ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", SDDL_REVISION_1, &sd, nullptr)){
					sa.lpSecurityDescriptor = sd;
					CreateDirectoryW(folder.c_str(), &sa);
					LocalFree(sd);
				}else{
					CreateDirectoryW(folder.c_str(), nullptr);
				}
			}
		});
		return folder;
	}

	static mutex logLock;
	static bool logConsole = false;

	void LogToConsole(bool on){
		logConsole = on;
	}

	void Log(const wchar_t* camera, const char* format, ...){
		char message[2048];
		va_list args;
		va_start(args, format);
		vsnprintf(message, sizeof(message), format, args);
		va_end(args);

		SYSTEMTIME t;
		GetLocalTime(&t);
		char line[2400];
		snprintf(line, sizeof(line), "%04d-%02d-%02d %02d:%02d:%02d  %s%s%s\r\n", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond,
			camera != nullptr ? Utf8(camera).c_str() : "", camera != nullptr ? ": " : "", message);

		lock_guard<mutex> lock(logLock);
		if(logConsole){
			fputs(line, stdout);
			fflush(stdout);
		}
		auto path = DataFolder() + L"\\recorder.log";
		WIN32_FILE_ATTRIBUTE_DATA info;
		if(GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &info) && info.nFileSizeLow > 5 * 1024 * 1024){
			MoveFileExW(path.c_str(), (DataFolder() + L"\\recorder.1.log").c_str(), MOVEFILE_REPLACE_EXISTING);
		}
		FILE* file = nullptr;
		if(_wfopen_s(&file, path.c_str(), L"ab") == 0 && file != nullptr){
			fputs(line, file);
			fclose(file);
		}
	}

	static const char entropyText[] = "ODM Recorder";

	string Unprotect(const wstring& base64){
		if(base64.empty()){
			return string();
		}
		DWORD size = 0;
		if(!CryptStringToBinaryW(base64.c_str(), 0, CRYPT_STRING_BASE64, nullptr, &size, nullptr, nullptr)){
			return string();
		}
		vector<BYTE> data(size);
		if(!CryptStringToBinaryW(base64.c_str(), 0, CRYPT_STRING_BASE64, data.data(), &size, nullptr, nullptr)){
			return string();
		}
		DATA_BLOB in = { size, data.data() }, entropy = { (DWORD)(sizeof(entropyText) - 1), (BYTE*)entropyText }, out = {};
		if(!CryptUnprotectData(&in, nullptr, &entropy, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &out)){
			return string();
		}
		string password((const char*)out.pbData, out.cbData);
		SecureZeroMemory(out.pbData, out.cbData);
		LocalFree(out.pbData);
		return password;
	}

	wstring Protect(const string& password){
		if(password.empty()){
			return wstring();
		}
		DATA_BLOB in = { (DWORD)password.size(), (BYTE*)password.data() }, entropy = { (DWORD)(sizeof(entropyText) - 1), (BYTE*)entropyText }, out = {};
		if(!CryptProtectData(&in, L"ODM Recorder", &entropy, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN | CRYPTPROTECT_LOCAL_MACHINE, &out)){
			return wstring();
		}
		DWORD size = 0;
		CryptBinaryToStringW(out.pbData, out.cbData, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, nullptr, &size);
		wstring text(size, L'\0');
		CryptBinaryToStringW(out.pbData, out.cbData, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, &text[0], &size);
		text.resize(size);
		LocalFree(out.pbData);
		return text;
	}

	wstring CameraSettings::Signature() const{
		return name + L"|" + folder + L"|" + Wide(rtsp) + L"|" + Wide(user) + L"|" + Wide(password) + L"|" + (tcp ? L"t" : L"u") + (enabled ? L"1" : L"0");
	}

	wstring Settings::StorageSignature() const{
		return recordingsFolder + L"|" + Wide(nasUser) + L"|" + Wide(nasPassword) + L"|" + to_wstring(segmentMinutes);
	}

	wstring SettingsPath(){
		return DataFolder() + L"\\recorder.ini";
	}

	FILETIME SettingsWriteTime(){
		WIN32_FILE_ATTRIBUTE_DATA info = {};
		GetFileAttributesExW(SettingsPath().c_str(), GetFileExInfoStandard, &info);
		return info.ftLastWriteTime;
	}

	static wstring ReadString(const wstring& path, const wchar_t* section, const wchar_t* key, const wchar_t* fallback){
		vector<wchar_t> buffer(4096);
		GetPrivateProfileStringW(section, key, fallback, buffer.data(), (DWORD)buffer.size(), path.c_str());
		return buffer.data();
	}

	static int ReadInt(const wstring& path, const wchar_t* section, const wchar_t* key, int fallback, int low, int high){
		int value = (int)GetPrivateProfileIntW(section, key, fallback, path.c_str());
		return value < low ? low : value > high ? high : value;
	}

	Settings ReadSettings(){
		Settings s;
		auto path = SettingsPath();
		s.recordingsFolder = ReadString(path, L"settings", L"folder", L"C:\\ODM Recordings");
		while(s.recordingsFolder.size() > 3 && (s.recordingsFolder.back() == L'\\' || s.recordingsFolder.back() == L'/')){
			s.recordingsFolder.pop_back();
		}
		s.nasUser = Utf8(ReadString(path, L"settings", L"nasUser", L""));
		s.nasPassword = Unprotect(ReadString(path, L"settings", L"nasPassword", L""));
		s.minFreePercent = ReadInt(path, L"settings", L"minFreePercent", 10, 1, 90);
		s.segmentMinutes = ReadInt(path, L"settings", L"segmentMinutes", 15, 1, 60);

		vector<wchar_t> names(65536);
		DWORD length = GetPrivateProfileSectionNamesW(names.data(), (DWORD)names.size(), path.c_str());
		for(const wchar_t* section = names.data(); section < names.data() + length && *section != 0; section += wcslen(section) + 1){
			if(_wcsnicmp(section, L"camera:", 7) != 0){
				continue;
			}
			CameraSettings c;
			c.id = section + 7;
			c.name = ReadString(path, section, L"name", c.id.c_str());
			c.folder = policy::FolderName(ReadString(path, section, L"folder", c.name.c_str()));
			c.rtsp = Utf8(ReadString(path, section, L"rtsp", L""));
			c.user = Utf8(ReadString(path, section, L"user", L""));
			c.password = Unprotect(ReadString(path, section, L"password", L""));
			c.tcp = _wcsicmp(ReadString(path, section, L"transport", L"tcp").c_str(), L"udp") != 0;
			c.enabled = ReadInt(path, section, L"enabled", 0, 0, 1) != 0 && !c.rtsp.empty();
			c.keepDays = ReadInt(path, section, L"keepDays", 14, 0, 3650);
			s.cameras.push_back(c);
		}
		return s;
	}
}
