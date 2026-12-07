#pragma once

// The recorder's decisions as plain functions (file names, rotation, retention), so they can be
// checked without cameras or disks (odm-recorder --selftest).
//
// Recordings are laid out as
//     <recordings folder>\<camera folder>\<local date>\<start>.mkv              (being written)
//     <recordings folder>\<camera folder>\<local date>\<start>_<end>.mkv        (finished)
// where <start> and <end> are local times with their UTC offset, HHMMSS+HHMM / HHMMSS-HHMM:
// readable in Explorer, and never ambiguous when the clocks go back in the fall.

#include <string>
#include <cstdint>
#include <cwchar>
#include <ctime>

namespace recorder{
	namespace policy{

		///<summary>a moment as seconds since 1970 (UTC), and the local clock's offset from UTC then</summary>
		struct Moment{
			int64_t utc;
			int offsetMinutes;		//(local - UTC, e.g. -360 for CST)
		};

		///<summary>the local time of a moment, as calendar fields</summary>
		inline tm LocalFields(Moment m){
			tm fields = {};
			__time64_t local = m.utc + (int64_t)m.offsetMinutes * 60;
			_gmtime64_s(&fields, &local);
			return fields;
		}

		///<summary>now, with this computer's current UTC offset</summary>
		inline Moment Now(){
			Moment m;
			m.utc = _time64(nullptr);
			tm local = {};
			__time64_t t = m.utc;
			_localtime64_s(&local, &t);
			m.offsetMinutes = (int)((_mkgmtime64(&local) - m.utc) / 60);
			return m;
		}

		///<summary>"153000-0600"</summary>
		inline std::wstring TimeName(Moment m){
			auto f = LocalFields(m);
			int offset = m.offsetMinutes < 0 ? -m.offsetMinutes : m.offsetMinutes;
			wchar_t text[32];
			swprintf_s(text, L"%02d%02d%02d%c%02d%02d", f.tm_hour, f.tm_min, f.tm_sec,
				m.offsetMinutes < 0 ? L'-' : L'+', offset / 60, offset % 60);
			return text;
		}

		///<summary>"2026-12-07": the folder for a day's recordings (the local date the file starts on)</summary>
		inline std::wstring DayFolder(Moment m){
			auto f = LocalFields(m);
			wchar_t text[16];
			swprintf_s(text, L"%04d-%02d-%02d", f.tm_year + 1900, f.tm_mon + 1, f.tm_mday);
			return text;
		}

		inline std::wstring OpenFileName(Moment start){
			return TimeName(start) + L".mkv";
		}

		inline std::wstring FinishedFileName(Moment start, Moment end){
			return TimeName(start) + L"_" + TimeName(end) + L".mkv";
		}

		///<summary>reads "HHMMSS+HHMM" at text, with the day's date, into a moment; false if it isn't one</summary>
		inline bool ParseTime(const wchar_t* text, int year, int month, int day, Moment* m){
			int h, mi, s, oh, om;
			wchar_t sign;
			for(int i = 0; i < 11; ++i){
				if(text[i] == 0){
					return false;
				}
			}
			if(swscanf_s(text, L"%2d%2d%2d%c%2d%2d", &h, &mi, &s, &sign, 1, &oh, &om) != 6 || (sign != L'+' && sign != L'-') ||
				h > 23 || mi > 59 || s > 60 || oh > 14 || om > 59){
				return false;
			}
			tm fields = {};
			fields.tm_year = year - 1900;
			fields.tm_mon = month - 1;
			fields.tm_mday = day;
			fields.tm_hour = h;
			fields.tm_min = mi;
			fields.tm_sec = s;
			int offset = (oh * 60 + om) * (sign == L'-' ? -1 : 1);
			m->offsetMinutes = offset;
			m->utc = _mkgmtime64(&fields) - (int64_t)offset * 60;
			return true;
		}

		///<summary>a recording's file name, read back</summary>
		struct Segment{
			Moment start;
			Moment end;
			bool finished;		//(false: being written, or cut short by a crash or power failure)
		};

		///<summary>parses "<start>.mkv" or "<start>_<end>.mkv" in the folder of the date dayFolder
		///("2026-12-07"). An end earlier than the start is on the next day (a file over midnight).</summary>
		inline bool ParseSegment(const std::wstring& dayFolder, const std::wstring& fileName, Segment* segment){
			int year, month, day;
			if(swscanf_s(dayFolder.c_str(), L"%4d-%2d-%2d", &year, &month, &day) != 3 || dayFolder.size() != 10){
				return false;
			}
			if(fileName.size() < 15 || _wcsicmp(fileName.c_str() + fileName.size() - 4, L".mkv") != 0){
				return false;
			}
			if(!ParseTime(fileName.c_str(), year, month, day, &segment->start)){
				return false;
			}
			if(fileName.size() == 15){
				segment->finished = false;
				segment->end = segment->start;
				return true;
			}
			if(fileName.size() != 27 || fileName[11] != L'_' || !ParseTime(fileName.c_str() + 12, year, month, day, &segment->end)){
				return false;
			}
			while(segment->end.utc < segment->start.utc){
				segment->end.utc += 24 * 3600;
			}
			segment->finished = true;
			return true;
		}

		///<summary>whether to start a new file at this packet: only at a video key frame (so every file
		///starts with a picture), once the file has run for the segment length</summary>
		inline bool StartNewFile(bool fileOpen, bool videoKeyFrame, int64_t secondsInFile, int segmentSeconds){
			if(!videoKeyFrame){
				return false;
			}
			return !fileOpen || secondsInFile >= segmentSeconds;
		}

		///<summary>whether a finished recording is old enough to delete: it ended more than keepDays ago
		///(0 days: kept until disk space runs low)</summary>
		inline bool Expired(int64_t endUtc, int64_t nowUtc, int keepDays){
			return keepDays > 0 && nowUtc - endUtc > (int64_t)keepDays * 24 * 3600;
		}

		///<summary>whether the disk is too full: free space below minFreePercent of the drive</summary>
		inline bool TooFull(uint64_t freeBytes, uint64_t totalBytes, int minFreePercent){
			if(totalBytes == 0){
				return false;
			}
			return freeBytes * 100 < totalBytes * (uint64_t)minFreePercent;
		}

		///<summary>a camera's name as a folder name: characters Windows doesn't allow become '_',
		///trailing dots and spaces go, and an empty name becomes "camera"</summary>
		inline std::wstring FolderName(const std::wstring& name){
			std::wstring out;
			for(auto c: name){
				out += (c < 32 || wcschr(L"<>:\"/\\|?*", c) != nullptr) ? L'_' : c;
			}
			while(!out.empty() && (out.back() == L'.' || out.back() == L' ')){
				out.pop_back();
			}
			while(!out.empty() && out.front() == L' '){
				out.erase(out.begin());
			}
			if(out.empty()){
				out = L"camera";
			}
			static const wchar_t* reserved[] = { L"CON", L"PRN", L"AUX", L"NUL", L"COM1", L"COM2", L"COM3", L"COM4",
				L"COM5", L"COM6", L"COM7", L"COM8", L"COM9", L"LPT1", L"LPT2", L"LPT3", L"LPT4", L"LPT5", L"LPT6", L"LPT7", L"LPT8", L"LPT9" };
			for(auto r: reserved){
				if(_wcsicmp(out.c_str(), r) == 0){
					out += L"_";
				}
			}
			return out;
		}

		///<summary>"\\server\share" of a UNC path ("" when it isn't one)</summary>
		inline std::wstring ShareOf(const std::wstring& path){
			if(path.size() < 5 || path[0] != L'\\' || path[1] != L'\\'){
				return L"";
			}
			auto server = path.find(L'\\', 2);
			if(server == std::wstring::npos || server == 2){
				return L"";
			}
			auto share = path.find(L'\\', server + 1);
			auto result = path.substr(0, share);
			return result.size() > server + 1 ? result : L"";
		}
	}
}
