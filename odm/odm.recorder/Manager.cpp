#include "Manager.hpp"

extern "C"{
#include <libavformat/avformat.h>
}

#include <set>
#include <algorithm>

namespace recorder{
	using namespace std;

	void Manager::Run(HANDLE stopEvent){
		FILETIME settingsTime = {};
		ULONGLONG nextCleanUp = GetTickCount64() + 60 * 1000;	//(a minute after starting, then every 10 minutes)
		bool first = true;
		for(;;){
			auto time = SettingsWriteTime();
			if(first || CompareFileTime(&time, &settingsTime) != 0){
				// (ODM may still be writing it: read it once it has been quiet for a moment)
				if(!first){
					Sleep(500);
					time = SettingsWriteTime();
				}
				settingsTime = time;
				Apply(ReadSettings());
				if(!first){
					nextCleanUp = min(nextCleanUp, GetTickCount64() + 10 * 1000);
				}
				first = false;
			}
			if(GetTickCount64() >= nextCleanUp){
				CleanUp();
				nextCleanUp = GetTickCount64() + 10 * 60 * 1000;
			}
			WriteStatus();
			if(WaitForSingleObject(stopEvent, 5000) == WAIT_OBJECT_0){
				break;
			}
		}
		StopAll();
		WriteStatus();
	}

	void Manager::StopAll(){
		// (all at once: each closes its file and stream, which can take a few seconds)
		for(auto& r: recorders){
			r.second->Stop();
		}
		recorders.clear();
	}

	void Manager::Apply(const Settings& newSettings){
		auto signature = newSettings.StorageSignature();
		if(signature != storageSignature){
			if(!storageSignature.empty() || !recorders.empty()){
				Log(nullptr, "recordings folder or segment length changed: restarting all recordings");
			}
			StopAll();
			storage.Configure(newSettings);
			storageSignature = signature;
			Log(nullptr, "recordings folder: %s%s, files of %d minutes, keeping %d%% of the drive free", Utf8(newSettings.recordingsFolder).c_str(),
				newSettings.nasUser.empty() ? "" : " (with a NAS login)", newSettings.segmentMinutes, newSettings.minFreePercent);
		}
		set<wstring> wanted;
		for(auto& camera: newSettings.cameras){
			if(!camera.enabled){
				continue;
			}
			wanted.insert(camera.id);
			auto found = recorders.find(camera.id);
			if(found != recorders.end() && found->second->Camera().Signature() == camera.Signature()){
				continue;
			}
			if(found != recorders.end()){
				Log(camera.name.c_str(), "settings changed: restarting");
				found->second->Stop();
				recorders.erase(found);
			}
			auto recorder = make_unique<CameraRecorder>(camera, &storage, newSettings.segmentMinutes);
			recorder->Start();
			recorders[camera.id] = move(recorder);
		}
		for(auto i = recorders.begin(); i != recorders.end();){
			if(wanted.count(i->first) == 0){
				i->second->Stop();
				i = recorders.erase(i);
			}else{
				++i;
			}
		}
		settings = newSettings;
	}

	static wstring Escape(wstring text){
		// (one line per value: no line breaks)
		for(auto& c: text){
			if(c == L'\r' || c == L'\n'){
				c = L' ';
			}
		}
		return text;
	}

	void Manager::WriteStatus(){
		wstring text = L"; written by the ODM Recorder service every few seconds\r\n[service]\r\n";
		text += L"updated=" + to_wstring(_time64(nullptr)) + L"\r\n";
		text += L"pid=" + to_wstring(GetCurrentProcessId()) + L"\r\n";
		auto problem = storage.Problem();
		text += L"storage=" + wstring(problem.empty() ? L"ok" : L"unavailable") + L"\r\n";
		text += L"storageProblem=" + Escape(problem) + L"\r\n";
		ULARGE_INTEGER freeBytes = {}, totalBytes = {};
		auto folder = storage.Folder();
		if(!folder.empty() && GetDiskFreeSpaceExW((folder + L"\\").c_str(), &freeBytes, &totalBytes, nullptr)){
			text += L"freeBytes=" + to_wstring(freeBytes.QuadPart) + L"\r\n";
			text += L"totalBytes=" + to_wstring(totalBytes.QuadPart) + L"\r\n";
		}
		for(auto& camera: settings.cameras){
			text += L"[camera:" + camera.id + L"]\r\n";
			auto found = recorders.find(camera.id);
			if(found == recorders.end()){
				text += L"state=off\r\n";
				continue;
			}
			auto status = found->second->Status();
			text += L"state=" + status.state + L"\r\n";
			text += L"since=" + to_wstring(status.since) + L"\r\n";
			text += L"file=" + Escape(status.file) + L"\r\n";
			text += L"error=" + Escape(status.error) + L"\r\n";
		}
		auto path = DataFolder() + L"\\status.ini";
		auto temporary = path + L".new";
		auto file = CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
		if(file == INVALID_HANDLE_VALUE){
			return;
		}
		DWORD written = 0;
		const wchar_t bom = 0xFEFF;
		WriteFile(file, &bom, sizeof(bom), &written, nullptr);
		WriteFile(file, text.c_str(), (DWORD)(text.size() * sizeof(wchar_t)), &written, nullptr);
		CloseHandle(file);
		MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING);
	}

	double RecordedSeconds(const wstring& path){
		AVFormatContext* input = nullptr;
		auto path8 = Utf8(path);
		if(avformat_open_input(&input, path8.c_str(), nullptr, nullptr) < 0){
			return -1;
		}
		double seconds = -1;
		if(input->duration > 0 && input->duration != AV_NOPTS_VALUE){
			seconds = input->duration / (double)AV_TIME_BASE;
		}else{
			auto packet = av_packet_alloc();
			while(packet != nullptr && av_read_frame(input, packet) >= 0){
				auto ts = packet->pts != AV_NOPTS_VALUE ? packet->pts : packet->dts;
				if(ts != AV_NOPTS_VALUE){
					double t = (ts + max<int64_t>(packet->duration, 0)) * av_q2d(input->streams[packet->stream_index]->time_base);
					seconds = max(seconds, t);
				}
				av_packet_unref(packet);
			}
			av_packet_free(&packet);
		}
		avformat_close_input(&input);
		return seconds;
	}

	struct FoundFile{
		wstring path;
		wstring day;
		int64_t endUtc;
		const CameraSettings* camera;
	};

	void Manager::CleanUp(){
		if(!storage.Available()){
			return;
		}
		auto root = storage.Folder();
		set<wstring> active;
		for(auto& r: recorders){
			auto file = r.second->CurrentFile();
			if(!file.empty()){
				active.insert(file);
			}
		}
		auto now = _time64(nullptr);
		vector<FoundFile> all;
		int deleted = 0, named = 0;
		for(auto& camera: settings.cameras){
			auto cameraFolder = root + L"\\" + camera.folder;
			WIN32_FIND_DATAW day;
			auto days = FindFirstFileW((cameraFolder + L"\\????-??-??").c_str(), &day);
			if(days == INVALID_HANDLE_VALUE){
				continue;
			}
			vector<wstring> dayNames;
			do{
				if((day.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0){
					dayNames.push_back(day.cFileName);
				}
			}while(FindNextFileW(days, &day));
			FindClose(days);
			for(auto& dayName: dayNames){
				auto dayFolder = cameraFolder + L"\\" + dayName;
				WIN32_FIND_DATAW file;
				auto files = FindFirstFileW((dayFolder + L"\\*.mkv").c_str(), &file);
				vector<wstring> names;
				if(files != INVALID_HANDLE_VALUE){
					do{
						names.push_back(file.cFileName);
					}while(FindNextFileW(files, &file));
					FindClose(files);
				}
				for(auto& name: names){
					auto path = dayFolder + L"\\" + name;
					policy::Segment segment;
					if(!policy::ParseSegment(dayName, name, &segment) || active.count(path) != 0){
						continue;
					}
					if(!segment.finished){
						// cut short (power failure, crash) or still open in ODM when it finished: name it
						auto seconds = RecordedSeconds(path);
						policy::Moment end = segment.start;
						end.utc += seconds > 0 ? (int64_t)(seconds + 0.5) : 0;
						if(seconds < 0){
							WIN32_FILE_ATTRIBUTE_DATA info;
							if(GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &info) && info.nFileSizeHigh == 0 && info.nFileSizeLow < 4096){
								DeleteFileW(path.c_str());		//(nothing recorded in it)
								continue;
							}
						}
						auto finished = dayFolder + L"\\" + policy::FinishedFileName(segment.start, end);
						if(MoveFileExW(path.c_str(), finished.c_str(), 0)){
							path = finished;
							++named;
						}
						segment.end = end;
					}
					if(policy::Expired(segment.end.utc, now, camera.keepDays)){
						if(DeleteFileW(path.c_str())){
							++deleted;
						}
						continue;
					}
					all.push_back({ path, dayFolder, segment.end.utc, &camera });
				}
				RemoveDirectoryW(dayFolder.c_str());		//(only when empty)
			}
		}
		if(deleted > 0 || named > 0){
			Log(nullptr, "clean-up: %d recording(s) past their days deleted, %d cut-short file(s) named", deleted, named);
		}

		// low on space: the oldest recordings go first, whichever camera they're from
		ULARGE_INTEGER freeBytes = {}, totalBytes = {};
		if(!GetDiskFreeSpaceExW((root + L"\\").c_str(), &freeBytes, &totalBytes, nullptr) ||
			!policy::TooFull(freeBytes.QuadPart, totalBytes.QuadPart, settings.minFreePercent)){
			return;
		}
		sort(all.begin(), all.end(), [](const FoundFile& a, const FoundFile& b){ return a.endUtc < b.endUtc; });
		int freed = 0;
		for(auto& file: all){
			if(!GetDiskFreeSpaceExW((root + L"\\").c_str(), &freeBytes, &totalBytes, nullptr) ||
				!policy::TooFull(freeBytes.QuadPart, totalBytes.QuadPart, settings.minFreePercent)){
				break;
			}
			if(DeleteFileW(file.path.c_str())){
				++freed;
				RemoveDirectoryW(file.day.c_str());
			}
		}
		Log(nullptr, "clean-up: the drive was below %d%% free: %d oldest recording(s) deleted", settings.minFreePercent, freed);
	}
}
