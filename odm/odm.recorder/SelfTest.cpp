// Checks of the recorder's decisions (odm-recorder --selftest): exit code 0 when all pass.

#include "RecorderPolicy.hpp"
#include "Common.hpp"
#include <cstdio>

using namespace recorder;
using namespace recorder::policy;

static int failures = 0, checks = 0;

static void Check(bool ok, const char* what){
	++checks;
	if(!ok){
		++failures;
		printf("FAILED: %s\n", what);
	}
}

int SelfTest(){
	// names: local time with its offset, readable and unambiguous
	Moment m = { 1765121400, -360 };		//(2025-12-07 15:30:00 UTC = 09:30:00 CST)
	Check(TimeName(m) == L"093000-0600", "time name with a negative offset");
	Check(DayFolder(m) == L"2025-12-07", "day folder in local time");
	Moment ist = { 1765121400, 330 };		//(India, +05:30: 21:00:00)
	Check(TimeName(ist) == L"210000+0530", "time name with a half-hour offset");
	Moment lateCst = { 1765166400, -360 };	//(2025-12-08 04:00 UTC = 2025-12-07 22:00 CST: still the 7th locally)
	Check(DayFolder(lateCst) == L"2025-12-07", "day folder is the local date, not the UTC one");

	// reading names back
	Segment s;
	Check(ParseSegment(L"2025-12-07", L"093000-0600.mkv", &s) && !s.finished && s.start.utc == 1765121400, "open file parses");
	Check(ParseSegment(L"2025-12-07", L"093000-0600_094500-0600.mkv", &s) && s.finished && s.end.utc - s.start.utc == 900, "finished file parses");
	Check(ParseSegment(L"2025-12-07", L"235500-0600_001000-0600.mkv", &s) && s.end.utc - s.start.utc == 900, "file over midnight");
	// fall back: 01:50 CDT (-0500) to 01:05 CST (-0600) is 15 minutes later, not 45 earlier
	Check(ParseSegment(L"2025-11-02", L"015000-0500_010500-0600.mkv", &s) && s.end.utc - s.start.utc == 15 * 60, "DST fall-back");
	Check(ParseSegment(L"2025-11-02", L"013000-0500.mkv", &s) && ParseSegment(L"2025-11-02", L"013000-0600.mkv", &s), "the repeated hour has two names");
	Check(!ParseSegment(L"2025-12-07", L"notes.mkv", &s), "other files ignored");
	Check(!ParseSegment(L"2025-12-07", L"093000-0600.mp4", &s), "other types ignored");
	Check(!ParseSegment(L"Dec 7", L"093000-0600.mkv", &s), "other folders ignored");
	Check(!ParseSegment(L"2025-12-07", L"253000-0600.mkv", &s), "impossible hour");
	Check(FinishedFileName(m, Moment{ m.utc + 900, -360 }) == L"093000-0600_094500-0600.mkv", "finished name");

	// a new file only at a key frame
	Check(StartNewFile(false, true, 0, 900), "first file at the first key frame");
	Check(!StartNewFile(false, false, 0, 900), "never at a frame that isn't a key frame");
	Check(!StartNewFile(true, true, 899, 900), "not before the segment length");
	Check(StartNewFile(true, true, 900, 900), "at the segment length");
	Check(!StartNewFile(true, false, 5000, 900), "waits for the next key frame");

	// retention
	Check(!Expired(1000, 1000 + 14 * 86400, 14), "exactly 14 days: kept");
	Check(Expired(1000, 1001 + 14 * 86400, 14), "over 14 days: deleted");
	Check(!Expired(0, 1LL << 40, 0), "0 days: kept until space runs low");
	Check(TooFull(9, 100, 10) && !TooFull(10, 100, 10), "free space floor");
	Check(!TooFull(0, 0, 10), "unknown drive size: nothing deleted");

	// folder names
	Check(FolderName(L"Front: yard?") == L"Front_ yard_", "characters Windows refuses");
	Check(FolderName(L" Porch. ") == L"Porch", "trailing dots and spaces");
	Check(FolderName(L"") == L"camera", "empty name");
	Check(FolderName(L"con") == L"con_", "reserved name");
	Check(ShareOf(L"\\\\nas\\video\\ODM") == L"\\\\nas\\video", "share of a UNC path");
	Check(ShareOf(L"D:\\ODM") == L"", "not a UNC path");
	Check(ShareOf(L"\\\\nas") == L"", "server without a share");

	// passwords: DPAPI round trip
	auto sealed = Protect("p@ss: wörd");
	Check(!sealed.empty() && sealed.find(L"p@ss") == std::wstring::npos, "password encrypted");
	Check(Unprotect(sealed) == "p@ss: wörd", "password decrypted");
	Check(Unprotect(L"not base64!") == "", "bad data gives no password");

	printf("%d check(s), %d failed\n", checks, failures);
	return failures == 0 ? 0 : 1;
}
