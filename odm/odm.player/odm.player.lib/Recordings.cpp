// Playing recordings (the ODM Recorder's Matroska files) in the player: one file after another,
// skipping the gaps between them, at the speed and position the UI asks for through the shared
// header's playback block.

#include "odm.player.lib/all.h"
#include "odm.player.lib/PlayerLog.hpp"

extern "C"{
#include "libavutil/base64.h"
}

#include <vector>
#include <algorithm>
#include <cstring>

namespace onvifmp{
	using namespace std;

	///<summary>the recordings in an "odmplay:" url, in order</summary>
	static vector<Player::Recording> ParsePlaylist(const char* url){
		vector<Player::Recording> list;
		const char* encoded = url + 8;
		int size = (int)strlen(encoded);
		vector<uint8_t> text(size + 1);
		int length = av_base64_decode(text.data(), encoded, size);
		if(length <= 0){
			return list;
		}
		string lines((const char*)text.data(), length);
		size_t at = 0;
		while(at < lines.size()){
			auto end = lines.find('\n', at);
			if(end == string::npos){
				end = lines.size();
			}
			auto line = lines.substr(at, end - at);
			at = end + 1;
			long long start = 0, lengthMs = 0;
			int consumed = 0;
			if(sscanf_s(line.c_str(), "%lld %lld %n", &start, &lengthMs, &consumed) >= 2 && consumed > 0 && consumed < (int)line.size()){
				Player::Recording r;
				r.startMs = start;
				r.lengthMs = lengthMs;
				r.path = line.substr(consumed);
				while(!r.path.empty() && (r.path.back() == '\r' || r.path.back() == ' ')){
					r.path.pop_back();
				}
				list.push_back(r);
			}
		}
		sort(list.begin(), list.end(), [](const Player::Recording& a, const Player::Recording& b){ return a.startMs < b.startMs; });
		return list;
	}

	static wstring Wide(const string& text){
		int n = MultiByteToWideChar(CP_UTF8, 0, text.c_str(), (int)text.size(), nullptr, 0);
		wstring w(n, L'\0');
		MultiByteToWideChar(CP_UTF8, 0, text.c_str(), (int)text.size(), &w[0], n);
		return w;
	}

	///<summary>true: the recorder is still writing this file - it has an unfinished name ("HHMMSS-0700.mkv")
	///and no recording follows it in its folder</summary>
	static bool BeingWritten(const string& path){
		auto file = Wide(path);
		auto slash = file.find_last_of(L"\\/");
		auto folder = slash == wstring::npos ? wstring(L".") : file.substr(0, slash);
		auto name = slash == wstring::npos ? file : file.substr(slash + 1);
		if(name.size() != 15 || name.find(L'_') != wstring::npos){
			return false;
		}
		WIN32_FIND_DATAW found;
		auto search = FindFirstFileW((folder + L"\\*.mkv").c_str(), &found);
		if(search == INVALID_HANDLE_VALUE){
			return false;
		}
		bool last = true;
		do{
			if(_wcsicmp(found.cFileName, name.c_str()) > 0){
				last = false;		//(a later recording: this one is finished, or was cut short)
			}
		}while(last && FindNextFileW(search, &found));
		FindClose(search);
		return last;
	}

	bool Player::OpenRecording(const Recording& recording){
		Cleanup();
		packet = av_packet_alloc();
		if(packet == nullptr){
			return false;
		}
		if(avformat_open_input(&formatContext, recording.path.c_str(), nullptr, nullptr) < 0){
			formatContext = nullptr;
			return false;
		}
		int audio = -1;
		for(unsigned i = 0; i < formatContext->nb_streams; ++i){
			auto stream = formatContext->streams[i];
			auto parameters = stream->codecpar;
			if(videoStream < 0 && parameters->codec_type == AVMEDIA_TYPE_VIDEO && avcodec_find_decoder(parameters->codec_id) != nullptr){
				videoStream = (int)i;
			}else if(audio < 0 && parameters->codec_type == AVMEDIA_TYPE_AUDIO){
				audio = (int)i;
				stream->discard = AVDISCARD_ALL;
			}else{
				stream->discard = AVDISCARD_ALL;
			}
		}
		if(videoStream < 0 || !OpenDecoder()){
			Cleanup();
			return false;
		}
		OpenAudio(audio);
		return true;
	}

	void Player::RunRecordings(const char* url, IPlaybackController* playbackController){
		struct PlaybackSession: IPlaybackSession{
			atomic<bool> disposed;
			PlaybackSession(){
				disposed = false;
			}
			virtual void Dispose(){
				disposed = true;
			}
		}session;

		auto list = ParsePlaylist(url);
		camera = "recordings";
		auto vb = videoBuffer.get();
		if(vb == nullptr || vb->playback == nullptr){
			return;
		}
		auto block = reinterpret_cast<volatile PlaybackBlock*>(vb->playback);
		block->state = PlaybackLoading;
		block->positionUtcMs = list.empty() ? 0 : list.front().startMs;
		if(!playbackController->Initialized(&session)){
			return;
		}
		playerlog::Write("recordings", "playing %d recording(s)", (int)list.size());

		int current = -1;					//(the recording open)
		// the UI's seek and step requests already handled (the block starts at zero: a seek the UI sent
		// before this process was ready is carried out first)
		int lastSeek = 0;
		int lastStep = block->stepSeq;
		int64_t discardBefore = 0;			//(after a seek: frames before the target are decoded, not shown)
		// the clock: the moment anchorMs is shown at anchorTick; later moments at the speed
		int64_t anchorMs = 0;
		ULONGLONG anchorTick = GetTickCount64();
		int anchorSpeed = 100;
		bool anchorPaused = true;
		bool needAnchor = true;
		int64_t shownMs = block->positionUtcMs;
		int64_t lastFrameMs = -1, frameMs = 40;	//(the last frame decoded, and the time between frames)

		auto timeBaseMs = [&](int64_t ts, AVRational tb)->int64_t{
			return av_rescale_q(ts, tb, { 1, 1000 });
		};
		// opens the recording at or after the moment (false: none left)
		auto openAt = [&](int64_t momentMs)->bool{
			int found = -1;
			for(int i = 0; i < (int)list.size(); ++i){
				if(momentMs < list[i].startMs + list[i].lengthMs){
					found = i;
					break;
				}
			}
			while(found >= 0 && found < (int)list.size()){
				if(found == current || OpenRecording(list[found])){
					current = found;
					auto& r = list[found];
					int64_t offset = max<int64_t>(0, momentMs - r.startMs);
					auto stream = formatContext->streams[videoStream];
					av_seek_frame(formatContext, videoStream, av_rescale_q(offset, { 1, 1000 }, stream->time_base), AVSEEK_FLAG_BACKWARD);
					avcodec_flush_buffers(codecContext);
					if(audioContext != nullptr){
						avcodec_flush_buffers(audioContext);
					}
					audioOutput.Stop();
					discardBefore = max(momentMs, r.startMs);
					needAnchor = true;
					return true;
				}
				playerlog::Write("recordings", "can't open %s: skipped", list[found].path.c_str());
				++found;
			}
			Cleanup();
			current = -1;
			return false;
		};

		bool ok = !list.empty() && openAt(list.front().startMs);
		block->state = ok ? PlaybackPaused : PlaybackFailed;
		bool ended = !ok;
		// caught up with the file the recorder is writing: waiting until edgeTick, then going on
		// from just after the last frame shown
		bool atEdge = false;
		ULONGLONG edgeTick = 0;
		while(!session.disposed){
			// the UI's requests
			if(block->seekSeq != lastSeek){
				atEdge = false;
				lastSeek = block->seekSeq;
				int64_t target = block->seekUtcMs;
				ended = !openAt(target);
				if(!ended){
					shownMs = max(target, list[current].startMs);
					block->positionUtcMs = shownMs;
				}
			}
			bool paused = block->paused != 0;
			int speed = block->speedPercent;
			speed = speed < 25 ? 100 : speed > 1600 ? 1600 : speed;
			bool step = block->stepSeq != lastStep;
			if(paused != anchorPaused || speed != anchorSpeed){
				needAnchor = true;
			}
			if(ended){
				block->state = list.empty() ? PlaybackFailed : PlaybackEnded;
				audioOutput.Stop();
				Sleep(30);
				continue;
			}
			if(atEdge){
				if(GetTickCount64() < edgeTick){
					Sleep(15);
					continue;
				}
				atEdge = false;
				if(!BeingWritten(list[current].path)){
					// (the recorder moved on to another file: the UI reloads the list and carries on)
					ended = true;
					playerlog::Write("recordings", "end of the last recording");
					continue;
				}
				// what the recorder has added since: the demuxer reads on after a seek (to the key frame
				// before the last frame shown, which isn't shown again)
				auto& r = list[current];
				auto stream = formatContext->streams[videoStream];
				int64_t resume = lastFrameMs >= 0 ? lastFrameMs + 1 : r.startMs;
				av_seek_frame(formatContext, videoStream, av_rescale_q(max<int64_t>(0, resume - r.startMs), { 1, 1000 }, stream->time_base), AVSEEK_FLAG_BACKWARD);
				avcodec_flush_buffers(codecContext);
				if(audioContext != nullptr){
					avcodec_flush_buffers(audioContext);
				}
				discardBefore = resume;
				needAnchor = true;
			}
			if(paused && !step && discardBefore == 0){
				block->state = PlaybackPaused;
				audioOutput.Stop();
				anchorPaused = true;
				Sleep(15);
				continue;
			}
			block->state = paused ? PlaybackPaused : PlaybackPlaying;

			// the next packet (at the end of a file: the next recording, from its start)
			int result = av_read_frame(formatContext, packet);
			if(result < 0){
				if(current + 1 < (int)list.size()){
					// (a file that follows on from this one - the names are only to the second - continues
					// exactly after its last frame)
					auto& next = list[current + 1];
					if(lastFrameMs >= 0 && _abs64(next.startMs - (lastFrameMs + frameMs)) <= 2000){
						next.lengthMs += next.startMs - (lastFrameMs + frameMs);
						next.startMs = lastFrameMs + frameMs;
					}
					ended = !openAt(next.startMs);
				}else if(BeingWritten(list[current].path)){
					atEdge = true;
					edgeTick = GetTickCount64() + 1000;
				}else{
					ended = true;
					playerlog::Write("recordings", "end of the last recording");
				}
				continue;
			}
			auto& recording = list[current];
			if(packet->stream_index == audioStream){
				if(!paused && speed == 100 && discardBefore == 0){
					DecodeAudio(packet);
				}else{
					audioOutput.Stop();
				}
				av_packet_unref(packet);
				continue;
			}
			if(packet->stream_index != videoStream){
				av_packet_unref(packet);
				continue;
			}
			if(avcodec_send_packet(codecContext, packet) < 0){
				av_packet_unref(packet);
				continue;
			}
			av_packet_unref(packet);
			auto timeBase = formatContext->streams[videoStream]->time_base;
			bool interrupted = false;
			while(!interrupted && avcodec_receive_frame(codecContext, frame) == 0){
				auto ts = frame->best_effort_timestamp != AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
				int64_t moment = recording.startMs + (ts != AV_NOPTS_VALUE ? timeBaseMs(ts, timeBase) : 0);
				if(lastFrameMs >= 0 && moment > lastFrameMs && moment - lastFrameMs < 1000){
					frameMs = moment - lastFrameMs;
				}
				lastFrameMs = moment;
				if(discardBefore != 0){
					if(moment < discardBefore){
						av_frame_unref(frame);
						continue;
					}
					discardBefore = 0;
					needAnchor = true;
				}
				if(paused){
					// one frame at a time
					Render(frame);
					shownMs = moment;
					block->positionUtcMs = moment;
					lastStep = block->stepSeq;
					av_frame_unref(frame);
					interrupted = true;		//(back to waiting for the next step)
					continue;
				}
				if(needAnchor){
					anchorMs = moment;
					anchorTick = GetTickCount64();
					anchorSpeed = speed;
					anchorPaused = false;
					needAnchor = false;
				}
				// wait for the frame's moment (leaving early when the UI asks for something else)
				for(;;){
					auto due = anchorTick + (ULONGLONG)max<int64_t>(0, (moment - anchorMs) * 100 / anchorSpeed);
					auto now = GetTickCount64();
					if(now >= due || session.disposed){
						break;
					}
					if(block->seekSeq != lastSeek || (block->paused != 0) || block->speedPercent != anchorSpeed){
						break;
					}
					Sleep((DWORD)min<ULONGLONG>(due - now, 10));
				}
				if(block->seekSeq != lastSeek){
					interrupted = true;
					av_frame_unref(frame);
					continue;
				}
				// far behind (a slow PC at high speed): start the clock over rather than rush
				if(GetTickCount64() > anchorTick + (ULONGLONG)max<int64_t>(0, (moment - anchorMs) * 100 / anchorSpeed) + 1000){
					needAnchor = true;
				}
				Render(frame);
				shownMs = moment;
				block->positionUtcMs = moment;
				av_frame_unref(frame);
			}
		}
		playerlog::Write("recordings", "view closed");
		Cleanup();
	}
}
