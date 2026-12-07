// ODM Recorder: records cameras around the clock, for ODM's Recordings view.
//
//   odm-recorder.exe              (run by Windows as the "ODM Recorder" service)
//   odm-recorder.exe --install    registers and starts the service (the installer runs this)
//   odm-recorder.exe --uninstall  stops and removes it
//   odm-recorder.exe --console    records in this window instead, until Enter (for testing)
//   odm-recorder.exe --selftest   checks the recorder's decisions (names, rotation, retention)
//   odm-recorder.exe --export ... copies part of the recordings into one file (ODM's Export)

#include "Manager.hpp"

extern "C"{
#include <libavformat/avformat.h>
#include <libavutil/log.h>
}

#include <cstdio>
#include <iostream>

using namespace std;
using namespace recorder;

static const wchar_t serviceName[] = L"ODMRecorder";
static const wchar_t displayName[] = L"ODM Recorder";
static const wchar_t description[] = L"Records cameras set up in ONVIF Device Manager (ODM), and deletes old recordings.";

static SERVICE_STATUS_HANDLE statusHandle = nullptr;
static SERVICE_STATUS serviceStatus = {};
static HANDLE stopEvent = nullptr;

///<summary>the FFmpeg DLLs are in the program's 3rd folder (they're loaded on first use)</summary>
static void FindLibraries(){
	wchar_t exe[MAX_PATH];
	GetModuleFileNameW(nullptr, exe, MAX_PATH);
	wstring folder = exe;
	folder = folder.substr(0, folder.rfind(L'\\'));
	SetDllDirectoryW((folder + L"\\3rd").c_str());
}

static void ReportStatus(DWORD state, DWORD waitHint = 0){
	serviceStatus.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
	serviceStatus.dwCurrentState = state;
	serviceStatus.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
	serviceStatus.dwWaitHint = waitHint;
	static DWORD checkPoint = 1;
	serviceStatus.dwCheckPoint = state == SERVICE_RUNNING || state == SERVICE_STOPPED ? 0 : checkPoint++;
	SetServiceStatus(statusHandle, &serviceStatus);
}

static DWORD WINAPI ControlHandler(DWORD control, DWORD, LPVOID, LPVOID){
	if(control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN){
		ReportStatus(SERVICE_STOP_PENDING, 30000);
		SetEvent(stopEvent);
		return NO_ERROR;
	}
	return control == SERVICE_CONTROL_INTERROGATE ? NO_ERROR : ERROR_CALL_NOT_IMPLEMENTED;
}

static void WINAPI ServiceMain(DWORD, LPWSTR*){
	statusHandle = RegisterServiceCtrlHandlerExW(serviceName, ControlHandler, nullptr);
	if(statusHandle == nullptr){
		return;
	}
	ReportStatus(SERVICE_START_PENDING, 10000);
	stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
	av_log_set_level(AV_LOG_QUIET);
	Log(nullptr, "service started");
	ReportStatus(SERVICE_RUNNING);
	Manager manager;
	manager.Run(stopEvent);
	Log(nullptr, "service stopped");
	ReportStatus(SERVICE_STOPPED);
}

static int Install(){
	wchar_t exe[MAX_PATH];
	GetModuleFileNameW(nullptr, exe, MAX_PATH);
	wstring command = L"\"" + wstring(exe) + L"\"";
	auto manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_ALL_ACCESS);
	if(manager == nullptr){
		fwprintf(stderr, L"can't open the service manager (error %lu): run as administrator\n", GetLastError());
		return 1;
	}
	auto service = OpenServiceW(manager, serviceName, SERVICE_ALL_ACCESS);
	if(service != nullptr){
		ChangeServiceConfigW(service, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, command.c_str(),
			nullptr, nullptr, nullptr, nullptr, nullptr, displayName);
	}else{
		service = CreateServiceW(manager, serviceName, displayName, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START,
			SERVICE_ERROR_NORMAL, command.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr);
	}
	if(service == nullptr){
		fwprintf(stderr, L"can't register the service (error %lu)\n", GetLastError());
		CloseServiceHandle(manager);
		return 1;
	}
	SERVICE_DESCRIPTIONW text = { (LPWSTR)description };
	ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, &text);
	SERVICE_DELAYED_AUTO_START_INFO delayed = { TRUE };		//(after the network is up)
	ChangeServiceConfig2W(service, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed);
	SC_ACTION actions[3] = { { SC_ACTION_RESTART, 60000 }, { SC_ACTION_RESTART, 60000 }, { SC_ACTION_RESTART, 300000 } };
	SERVICE_FAILURE_ACTIONSW failure = {};
	failure.dwResetPeriod = 24 * 3600;
	failure.cActions = 3;
	failure.lpsaActions = actions;
	ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, &failure);
	DataFolder();			//(created now, with its restricted rights)
	if(!StartServiceW(service, 0, nullptr) && GetLastError() != ERROR_SERVICE_ALREADY_RUNNING){
		fwprintf(stderr, L"registered, but it didn't start (error %lu)\n", GetLastError());
	}
	CloseServiceHandle(service);
	CloseServiceHandle(manager);
	wprintf(L"the ODM Recorder service is installed\n");
	return 0;
}

static int Uninstall(){
	auto manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_ALL_ACCESS);
	if(manager == nullptr){
		fwprintf(stderr, L"can't open the service manager (error %lu): run as administrator\n", GetLastError());
		return 1;
	}
	auto service = OpenServiceW(manager, serviceName, SERVICE_ALL_ACCESS);
	if(service == nullptr){
		CloseServiceHandle(manager);
		wprintf(L"the service isn't installed\n");
		return 0;
	}
	SERVICE_STATUS status;
	if(ControlService(service, SERVICE_CONTROL_STOP, &status)){
		for(int i = 0; i < 60 && QueryServiceStatus(service, &status) && status.dwCurrentState != SERVICE_STOPPED; ++i){
			Sleep(500);
		}
	}
	bool removed = DeleteService(service) != 0;
	CloseServiceHandle(service);
	CloseServiceHandle(manager);
	wprintf(removed ? L"the ODM Recorder service is removed (recordings are kept)\n" : L"can't remove the service\n");
	return removed ? 0 : 1;
}

static int RunInConsole(){
	LogToConsole(true);
	av_log_set_level(AV_LOG_WARNING);
	stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
	Log(nullptr, "recording in this window (settings: %s); press Enter to stop", Utf8(SettingsPath()).c_str());
	std::thread waiter([]{
		string line;
		if(getline(cin, line)){			//(no input at all - run from a script: until it is ended)
			SetEvent(stopEvent);
		}
	});
	waiter.detach();
	SetConsoleCtrlHandler([](DWORD)->BOOL{ SetEvent(stopEvent); return TRUE; }, TRUE);
	Manager manager;
	manager.Run(stopEvent);
	return 0;
}

int SelfTest();
int Export(int argc, wchar_t** argv);

int wmain(int argc, wchar_t** argv){
	FindLibraries();
	wstring command = argc > 1 ? argv[1] : L"";
	if(command == L"--install"){
		return Install();
	}
	if(command == L"--uninstall"){
		return Uninstall();
	}
	if(command == L"--console"){
		return RunInConsole();
	}
	if(command == L"--selftest"){
		return SelfTest();
	}
	if(command == L"--export"){
		av_log_set_level(AV_LOG_ERROR);
		return Export(argc, argv);
	}
	if(command == L"--duration" && argc > 2){
		wprintf(L"%.3f\n", RecordedSeconds(argv[2]));
		return 0;
	}
	SERVICE_TABLE_ENTRYW table[] = { { (LPWSTR)serviceName, ServiceMain }, { nullptr, nullptr } };
	if(!StartServiceCtrlDispatcherW(table)){
		if(GetLastError() == ERROR_FAILED_SERVICE_CONTROLLER_CONNECT){
			wprintf(L"ODM Recorder: records cameras set up in ODM.\n\n"
				L"  --install    register and start the service\n"
				L"  --uninstall  stop and remove the service (recordings are kept)\n"
				L"  --console    record in this window instead, until Enter\n"
				L"  --selftest   check the recorder's decisions\n");
			return 0;
		}
		return 1;
	}
	return 0;
}
