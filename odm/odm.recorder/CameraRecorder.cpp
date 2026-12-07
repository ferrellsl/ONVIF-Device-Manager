#include "CameraRecorder.hpp"
#include "../odm.player/odm.player.lib/include/odm.player.lib/PlaybackPolicy.hpp"

extern "C"{
#include <libavformat/avformat.h>
#include <libavcodec/bsf.h>
#include <libavutil/avutil.h>
}

#include <winnetwk.h>
#include <shlobj.h>

#pragma comment(lib, "mpr.lib")

namespace recorder{
	using namespace std;

	static int RtspStatusOf(int error){
		switch(error){
			case AVERROR_HTTP_BAD_REQUEST: return 400;
			case AVERROR_HTTP_UNAUTHORIZED: return 401;
			case AVERROR_HTTP_FORBIDDEN: return 403;
			case AVERROR_HTTP_NOT_FOUND: return 404;
			case AVERROR_HTTP_OTHER_4XX: return 499;
			case AVERROR_HTTP_SERVER_ERROR: return 500;
			default: return 0;
		}
	}

	static string ErrorText(int error){
		if(error == AVERROR_EXIT){
			return "no answer in time";
		}
		char text[AV_ERROR_MAX_STRING_SIZE] = {};
		av_strerror(error, text, sizeof(text));
		return text;
	}

	static wstring WindowsError(DWORD error){
		wchar_t* text = nullptr;
		FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
			nullptr, error, 0, (LPWSTR)&text, 0, nullptr);
		wstring result = text != nullptr ? text : L"error " + to_wstring(error);
		LocalFree(text);
		while(!result.empty() && (result.back() == L'\n' || result.back() == L'\r' || result.back() == L' ' || result.back() == L'.')){
			result.pop_back();
		}
		return result;
	}

	// --- Storage ---

	void Storage::Configure(const Settings& settings){
		lock_guard<mutex> l(lock);
		folder = settings.recordingsFolder;
		nasUser = settings.nasUser;
		nasPassword = settings.nasPassword;
		ok = false;
		retryAt = 0;
	}

	wstring Storage::Folder(){
		lock_guard<mutex> l(lock);
		return folder;
	}

	wstring Storage::Problem(){
		lock_guard<mutex> l(lock);
		return problem;
	}

	///<summary>logs in to the NAS share with the saved account (a service running as LocalSystem
	///would reach it as the computer's account, which a home NAS doesn't accept)</summary>
	bool Storage::Connect(){
		auto share = policy::ShareOf(folder);
		if(share.empty() || nasUser.empty()){
			return true;
		}
		NETRESOURCEW resource = {};
		resource.dwType = RESOURCETYPE_DISK;
		resource.lpRemoteName = &share[0];
		auto user = Wide(nasUser), password = Wide(nasPassword);
		DWORD result = WNetAddConnection2W(&resource, password.c_str(), user.c_str(), 0);
		if(result == ERROR_SESSION_CREDENTIAL_CONFLICT || result == ERROR_ALREADY_ASSIGNED){
			WNetCancelConnection2W(share.c_str(), 0, TRUE);
			result = WNetAddConnection2W(&resource, password.c_str(), user.c_str(), 0);
		}
		SecureZeroMemory(&password[0], password.size() * sizeof(wchar_t));
		if(result != NO_ERROR){
			problem = L"can't log in to " + share + L": " + WindowsError(result);
			return false;
		}
		return true;
	}

	bool Storage::Available(){
		lock_guard<mutex> l(lock);
		if(ok){
			return true;
		}
		auto now = GetTickCount64();
		if(now < retryAt){
			return false;
		}
		retryAt = now + 30000;
		if(folder.empty()){
			problem = L"no recordings folder set";
			return false;
		}
		auto attributes = GetFileAttributesW(folder.c_str());
		if(attributes == INVALID_FILE_ATTRIBUTES && !Connect()){
			Log(nullptr, "storage unavailable: %s", Utf8(problem).c_str());
			return false;
		}
		int result = SHCreateDirectoryExW(nullptr, folder.c_str(), nullptr);
		attributes = GetFileAttributesW(folder.c_str());
		if(attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0){
			problem = L"can't use " + folder + L": " + WindowsError(result != ERROR_SUCCESS ? (DWORD)result : GetLastError());
			Log(nullptr, "storage unavailable: %s", Utf8(problem).c_str());
			return false;
		}
		if(!problem.empty()){
			Log(nullptr, "storage available again: %s", Utf8(folder).c_str());
		}
		problem.clear();
		ok = true;
		return true;
	}

	void Storage::Failed(){
		lock_guard<mutex> l(lock);
		if(ok){
			problem = L"writing to " + folder + L" failed";
		}
		ok = false;
		retryAt = GetTickCount64() + 30000;
	}

	// --- CameraRecorder ---

	CameraRecorder::CameraRecorder(const CameraSettings& camera, Storage* storage, int segmentMinutes)
		: camera(camera), storage(storage), segmentSeconds(segmentMinutes * 60){
		watch.self = this;
	}

	CameraRecorder::~CameraRecorder(){
		Stop();
		SecureZeroMemory(&camera.password[0], camera.password.size());
	}

	void CameraRecorder::Start(){
		thread = std::thread([this]{ Run(); });
	}

	void CameraRecorder::Stop(){
		stopping = true;
		{
			lock_guard<mutex> l(waitLock);
			waitSignal.notify_all();
		}
		if(thread.joinable()){
			thread.join();
		}
	}

	bool CameraRecorder::Wait(int seconds){
		unique_lock<mutex> l(waitLock);
		waitSignal.wait_for(l, chrono::seconds(seconds), [this]{ return stopping.load(); });
		return !stopping;
	}

	CameraStatus CameraRecorder::Status(){
		lock_guard<mutex> l(statusLock);
		return status;
	}

	wstring CameraRecorder::CurrentFile(){
		lock_guard<mutex> l(statusLock);
		return status.file;
	}

	void CameraRecorder::SetState(const wchar_t* state, const wstring& error){
		lock_guard<mutex> l(statusLock);
		if(status.state != state){
			status.since = _time64(nullptr);
		}
		status.state = state;
		status.error = error;
	}

	void CameraRecorder::Run(){
		Log(camera.name.c_str(), "recording started");
		int attempt = 0;			//(reopenings since video last arrived)
		bool videoArrived = false;
		while(!stopping){
			if(!storage->Available()){
				SetState(L"storage unavailable", storage->Problem());
				Wait(30);
				continue;
			}
			SetState(videoArrived ? L"reconnecting" : L"connecting");
			if(!Open()){
				auto error = openError;
				CloseInput();
				if(stopping){
					break;
				}
				auto status = RtspStatusOf(error);
				if(!onvifmp::policy::RetryAfter(status)){
					Log(camera.name.c_str(), "the camera refused the user name or password (401): not trying again until the settings change");
					SetState(L"wrong password", L"the camera refused the user name or password");
					while(Wait(3600)){}
					break;
				}
				++attempt;
				Log(camera.name.c_str(), "could not open the stream: %s; next try in %d s", ErrorText(error).c_str(), onvifmp::policy::ReconnectDelay(attempt));
				SetState(L"reconnecting", Wide(ErrorText(error)));
				Wait(onvifmp::policy::ReconnectDelay(attempt));
				continue;
			}

			// copy packets, starting a file at the first key frame and a new one each segment
			auto packet = av_packet_alloc();
			watch.reading = true;
			watch.lastVideo = GetTickCount64();
			watch.stalled = false;
			bool storageFailed = false;
			int result = 0;
			unsigned videoPackets = 0;
			while(!stopping && packet != nullptr){
				result = av_read_frame(input, packet);
				if(result == AVERROR(EAGAIN)){
					continue;
				}
				if(result < 0){
					break;
				}
				bool isVideo = packet->stream_index == videoIn;
				if(isVideo){
					watch.lastVideo = GetTickCount64();
					if(!videoArrived || attempt != 0){
						Log(camera.name.c_str(), "video arriving");
					}
					videoArrived = true;
					attempt = 0;
					++videoPackets;
				}
				if(!isVideo && packet->stream_index != audioIn){
					av_packet_unref(packet);
					continue;
				}
				bool keyFrame = isVideo && (packet->flags & AV_PKT_FLAG_KEY) != 0;
				bool timed = packet->dts != AV_NOPTS_VALUE || packet->pts != AV_NOPTS_VALUE;
				int64_t secondsInFile = output != nullptr ? (int64_t)((GetTickCount64() - fileStartTick) / 1000) : 0;
				if(policy::StartNewFile(output != nullptr, keyFrame, secondsInFile, segmentSeconds)){
					if(!timed){
						// (the first key frame after connecting comes before the stream's clock is known:
						// it is kept, and placed one frame before the next video packet)
						av_packet_free(&heldKeyFrame);
						heldKeyFrame = av_packet_clone(packet);
						av_packet_unref(packet);
						continue;
					}
					av_packet_free(&heldKeyFrame);
					CloseSegment();
					if(!storage->Available() || !OpenSegment(packet)){
						storageFailed = true;
						av_packet_unref(packet);
						break;
					}
					SetState(L"recording");
				}else if(heldKeyFrame != nullptr && isVideo && timed){
					auto stream = input->streams[videoIn];
					auto rate = stream->avg_frame_rate.num > 0 ? stream->avg_frame_rate : stream->r_frame_rate;
					int64_t frame = rate.num > 0 && rate.den > 0 ? av_rescale_q(1, av_inv_q(rate), stream->time_base) : av_rescale_q(1, { 1, 25 }, stream->time_base);
					auto next = packet->dts != AV_NOPTS_VALUE ? packet->dts : packet->pts;
					heldKeyFrame->dts = heldKeyFrame->pts = next - frame;
					CloseSegment();
					bool ok = storage->Available() && OpenSegment(heldKeyFrame) && Write(heldKeyFrame);
					av_packet_free(&heldKeyFrame);
					if(!ok){
						storageFailed = true;
						av_packet_unref(packet);
						break;
					}
					SetState(L"recording");
				}
				if(output != nullptr && !Write(packet)){
					storageFailed = true;
					av_packet_unref(packet);
					break;
				}
				av_packet_unref(packet);
			}
			av_packet_free(&packet);
			av_packet_free(&heldKeyFrame);
			watch.reading = false;
			CloseSegment();
			CloseInput();
			if(stopping){
				break;
			}
			if(storageFailed){
				storage->Failed();
				SetState(L"storage unavailable", storage->Problem());
				Log(camera.name.c_str(), "writing the recording failed: waiting for the storage");
				Wait(30);
				continue;
			}
			++attempt;
			if(watch.stalled){
				Log(camera.name.c_str(), "video stopped: no packets for 10 s (%u in this session); reopening in %d s", videoPackets, onvifmp::policy::ReconnectDelay(attempt));
			}else{
				Log(camera.name.c_str(), "the stream ended: %s (%u video packets); reopening in %d s", ErrorText(result).c_str(), videoPackets, onvifmp::policy::ReconnectDelay(attempt));
			}
			SetState(L"reconnecting", watch.stalled ? L"no video for 10 s" : Wide(ErrorText(result)));
			Wait(onvifmp::policy::ReconnectDelay(attempt));
		}
		CloseSegment();
		CloseInput();
		Log(camera.name.c_str(), "recording stopped");
	}

	///<summary>rtsp://user:password@host/... with the credentials percent-encoded</summary>
	static string UrlWithCredentials(const string& url, const string& user, const string& password){
		if(user.empty()){
			return url;
		}
		auto scheme = url.find("://");
		if(scheme == string::npos){
			return url;
		}
		auto encode = [](const string& s){
			static const char hex[] = "0123456789ABCDEF";
			string out;
			for(unsigned char c: s){
				if(isalnum(c) || c == '-' || c == '.' || c == '_' || c == '~'){
					out += (char)c;
				}else{
					out += '%';
					out += hex[c >> 4];
					out += hex[c & 15];
				}
			}
			return out;
		};
		auto hostStart = scheme + 3;
		return url.substr(0, hostStart) + encode(user) + (password.empty() ? "" : ":" + encode(password)) + "@" + url.substr(hostStart);
	}

	bool CameraRecorder::Open(){
		openError = AVERROR(ENOMEM);
		input = avformat_alloc_context();
		if(input == nullptr){
			return false;
		}
		input->interrupt_callback = { [](void* data)->int{
			auto w = static_cast<Watch*>(data);
			if(w->self->stopping){
				return 1;
			}
			auto now = GetTickCount64();
			if(w->openDeadline != 0 && now > w->openDeadline){
				return 1;
			}
			if(w->reading && now - w->lastVideo > 10000){
				w->stalled = true;
				return 1;
			}
			return 0;
		}, &watch };

		AVDictionary* options = nullptr;
		av_dict_set(&options, "rtsp_transport", camera.tcp ? "tcp" : "udp", 0);
		av_dict_set(&options, "timeout", "10000000", 0);
		av_dict_set(&options, "buffer_size", "5242880", 0);
		av_dict_set(&options, "max_delay", "500000", 0);
		auto url = UrlWithCredentials(camera.rtsp, camera.user, camera.password);
		watch.openDeadline = GetTickCount64() + 20000;
		auto result = avformat_open_input(&input, url.c_str(), nullptr, &options);
		SecureZeroMemory(&url[0], url.size());
		av_dict_free(&options);
		if(result < 0){
			watch.openDeadline = 0;
			input = nullptr;
			openError = result;
			return false;
		}
		// (the parameters of each stream: G.711's sample rate, H.265's picture size - a few packets)
		input->max_analyze_duration = 3 * AV_TIME_BASE;
		result = avformat_find_stream_info(input, nullptr);
		watch.openDeadline = 0;
		if(result < 0){
			openError = result;
			return false;
		}
		videoIn = audioIn = -1;
		for(unsigned i = 0; i < input->nb_streams; ++i){
			auto parameters = input->streams[i]->codecpar;
			if(videoIn < 0 && parameters->codec_type == AVMEDIA_TYPE_VIDEO && parameters->codec_id != AV_CODEC_ID_NONE){
				videoIn = (int)i;
			}else if(audioIn < 0 && parameters->codec_type == AVMEDIA_TYPE_AUDIO && parameters->codec_id != AV_CODEC_ID_NONE){
				audioIn = (int)i;
			}else{
				input->streams[i]->discard = AVDISCARD_ALL;
			}
		}
		if(videoIn < 0){
			openError = AVERROR_STREAM_NOT_FOUND;
			return false;
		}
		auto video = input->streams[videoIn]->codecpar;
		videoExtradata.assign(video->extradata, video->extradata + video->extradata_size);
		Log(camera.name.c_str(), "stream opened: %s %dx%d%s%s", avcodec_get_name(video->codec_id), video->width, video->height,
			audioIn >= 0 ? ", audio " : ", no audio", audioIn >= 0 ? avcodec_get_name(input->streams[audioIn]->codecpar->codec_id) : "");
		openError = 0;
		return true;
	}

	void CameraRecorder::CloseInput(){
		if(input != nullptr){
			avformat_close_input(&input);
		}
		videoIn = audioIn = -1;
	}

	///<summary>the codec's setup data (SPS/PPS, VPS for H.265) from a key frame, for cameras that
	///don't announce it in the stream description: players need it in the file's header</summary>
	static vector<uint8_t> ExtradataOf(const AVCodecParameters* parameters, const AVPacket* keyFrame){
		vector<uint8_t> extradata;
		auto filter = av_bsf_get_by_name("extract_extradata");
		AVBSFContext* context = nullptr;
		if(filter == nullptr || av_bsf_alloc(filter, &context) < 0){
			return extradata;
		}
		auto packet = av_packet_clone(keyFrame);
		if(packet != nullptr && avcodec_parameters_copy(context->par_in, parameters) >= 0 && av_bsf_init(context) >= 0 &&
			av_bsf_send_packet(context, packet) >= 0){
			auto out = av_packet_alloc();
			if(out != nullptr && av_bsf_receive_packet(context, out) >= 0){
				size_t size = 0;
				auto data = av_packet_get_side_data(out, AV_PKT_DATA_NEW_EXTRADATA, &size);
				if(data != nullptr && size > 0){
					extradata.assign(data, data + size);
				}
			}
			av_packet_free(&out);
		}
		av_packet_free(&packet);
		av_bsf_free(&context);
		return extradata;
	}

	static AVStream* AddStream(AVFormatContext* output, const AVStream* in, const vector<uint8_t>* extradata){
		auto stream = avformat_new_stream(output, nullptr);
		if(stream == nullptr || avcodec_parameters_copy(stream->codecpar, in->codecpar) < 0){
			return nullptr;
		}
		stream->codecpar->codec_tag = 0;
		if(extradata != nullptr && !extradata->empty() && stream->codecpar->extradata_size == 0){
			stream->codecpar->extradata = (uint8_t*)av_mallocz(extradata->size() + AV_INPUT_BUFFER_PADDING_SIZE);
			if(stream->codecpar->extradata != nullptr){
				memcpy(stream->codecpar->extradata, extradata->data(), extradata->size());
				stream->codecpar->extradata_size = (int)extradata->size();
			}
		}
		stream->time_base = in->time_base;
		return stream;
	}

	bool CameraRecorder::OpenSegment(const AVPacket* keyFrame){
		auto video = input->streams[videoIn];
		if(videoExtradata.empty()){
			videoExtradata = ExtradataOf(video->codecpar, keyFrame);
		}
		fileStart = policy::Now();
		fileStartTick = GetTickCount64();
		fileDay = policy::DayFolder(fileStart);
		auto folder = storage->Folder() + L"\\" + camera.folder + L"\\" + fileDay;
		int created = SHCreateDirectoryExW(nullptr, folder.c_str(), nullptr);
		if(created != ERROR_SUCCESS && created != ERROR_ALREADY_EXISTS && created != ERROR_FILE_EXISTS){
			Log(camera.name.c_str(), "can't create %s: %s", Utf8(folder).c_str(), Utf8(WindowsError(created)).c_str());
			return false;
		}
		filePath = folder + L"\\" + policy::OpenFileName(fileStart);
		auto path = Utf8(filePath);
		if(avformat_alloc_output_context2(&output, nullptr, "matroska", path.c_str()) < 0 || output == nullptr){
			Log(camera.name.c_str(), "can't set up a Matroska file");
			output = nullptr;
			return false;
		}
		auto videoStream = AddStream(output, video, &videoExtradata);
		AVStream* audioStream = nullptr;
		if(audioIn >= 0){
			audioStream = AddStream(output, input->streams[audioIn], nullptr);
		}
		if(videoStream == nullptr){
			CloseSegment();
			return false;
		}
		videoOut = videoStream->index;
		audioOut = audioStream != nullptr ? audioStream->index : -1;
		av_dict_set(&output->metadata, "title", Utf8(camera.name).c_str(), 0);
		char created8601[32];
		tm utc = {};
		__time64_t now = fileStart.utc;
		_gmtime64_s(&utc, &now);
		strftime(created8601, sizeof(created8601), "%Y-%m-%dT%H:%M:%S.000000Z", &utc);
		av_dict_set(&output->metadata, "creation_time", created8601, 0);
		av_dict_set(&output->metadata, "encoder", "ODM Recorder", 0);

		int result = avio_open(&output->pb, path.c_str(), AVIO_FLAG_WRITE);
		if(result < 0){
			Log(camera.name.c_str(), "can't create %s: %s", path.c_str(), ErrorText(result).c_str());
			CloseSegment();
			return false;
		}
		AVDictionary* options = nullptr;
		av_dict_set(&options, "cluster_time_limit", "2000", 0);		//(at most ~2 s lost on a power failure)
		av_dict_set(&options, "reserve_index_space", "262144", 0);	//(the seek index at the front: fast seeking)
		result = avformat_write_header(output, &options);
		av_dict_free(&options);
		if(result < 0){
			Log(camera.name.c_str(), "can't write %s: %s", path.c_str(), ErrorText(result).c_str());
			CloseSegment();
			return false;
		}
		auto start = keyFrame->dts != AV_NOPTS_VALUE ? keyFrame->dts : keyFrame->pts;
		videoStart = start != AV_NOPTS_VALUE ? start : 0;
		hasDts[0] = hasDts[1] = false;
		{
			lock_guard<mutex> l(statusLock);
			status.file = filePath;
		}
		Log(camera.name.c_str(), "new file %s", path.c_str());
		return true;
	}

	bool CameraRecorder::Write(AVPacket* packet){
		bool isVideo = packet->stream_index == videoIn;
		int outIndex = isVideo ? videoOut : audioOut;
		if(outIndex < 0){
			return true;
		}
		auto inStream = input->streams[packet->stream_index];
		auto outStream = output->streams[outIndex];
		// timestamps from the file's first key frame (audio from the same moment, in its own time base)
		int64_t offset = av_rescale_q(videoStart, input->streams[videoIn]->time_base, inStream->time_base);
		if(packet->dts == AV_NOPTS_VALUE){
			packet->dts = packet->pts;
		}
		if(packet->dts == AV_NOPTS_VALUE){
			return true;				//(no time: can't be placed)
		}
		if(packet->pts == AV_NOPTS_VALUE){
			packet->pts = packet->dts;
		}
		packet->dts -= offset;
		packet->pts -= offset;
		if(packet->dts < 0){
			return true;				//(audio from before the file's first picture)
		}
		av_packet_rescale_ts(packet, inStream->time_base, outStream->time_base);
		int slot = isVideo ? 0 : 1;
		if(hasDts[slot] && packet->dts <= lastDts[slot]){
			packet->dts = lastDts[slot] + 1;			//(never backwards: muxers refuse it)
			if(packet->pts < packet->dts){
				packet->pts = packet->dts;
			}
		}
		lastDts[slot] = packet->dts;
		hasDts[slot] = true;
		packet->stream_index = outIndex;
		packet->pos = -1;
		int result = av_interleaved_write_frame(output, packet);
		if(result < 0){
			Log(camera.name.c_str(), "writing failed: %s", ErrorText(result).c_str());
			return false;
		}
		return true;
	}

	void CameraRecorder::CloseSegment(){
		if(output == nullptr){
			return;
		}
		bool written = output->pb != nullptr;
		if(written){
			av_write_trailer(output);
			avio_closep(&output->pb);
		}
		avformat_free_context(output);
		output = nullptr;
		videoOut = audioOut = -1;
		{
			lock_guard<mutex> l(statusLock);
			status.file.clear();
		}
		if(written && !filePath.empty()){
			auto end = policy::Now();
			auto finished = filePath.substr(0, filePath.rfind(L'\\') + 1) + policy::FinishedFileName(fileStart, end);
			if(!MoveFileExW(filePath.c_str(), finished.c_str(), MOVEFILE_REPLACE_EXISTING)){
				// (being played in ODM right now: the clean-up names it later)
				Log(camera.name.c_str(), "can't rename the finished file yet (%s): it is named later", Utf8(WindowsError(GetLastError())).c_str());
			}
		}
		filePath.clear();
	}
}
