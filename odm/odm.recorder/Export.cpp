// odm-recorder --export <out.mkv> <from ms> <to ms> <start ms> <file> [<start ms> <file> ...]
// Copies the part of the recordings between two moments (ms since 1970, UTC) into one Matroska
// file, unchanged (no re-encoding): from the key frame at or before the start, to the end. Times
// in the clip run from its start; a gap between recordings stays a gap. Errors go to stderr.

#include "Common.hpp"

extern "C"{
#include <libavformat/avformat.h>
}

#include <cstdio>
#include <vector>
#include <algorithm>

using namespace std;
using namespace recorder;

static int Fail(const char* what, int error = 0){
	char text[AV_ERROR_MAX_STRING_SIZE] = {};
	if(error != 0){
		av_strerror(error, text, sizeof(text));
	}
	fprintf(stderr, "%s%s%s\n", what, error != 0 ? ": " : "", text);
	return 1;
}

int Export(int argc, wchar_t** argv){
	// argv: [0] exe, [1] --export, [2] out, [3] from, [4] to, then pairs
	if(argc < 7 || (argc - 5) % 2 != 0){
		return Fail("usage: --export <out.mkv> <from ms> <to ms> <start ms> <file> ...");
	}
	auto outPath = Utf8(argv[2]);
	int64_t fromMs = _wtoi64(argv[3]), toMs = _wtoi64(argv[4]);
	struct Part{ int64_t startMs; string path; };
	vector<Part> parts;
	for(int i = 5; i + 1 < argc; i += 2){
		parts.push_back({ _wtoi64(argv[i]), Utf8(argv[i + 1]) });
	}
	if(toMs <= fromMs){
		return Fail("the clip's end is before its start");
	}

	AVFormatContext* output = nullptr;
	if(avformat_alloc_output_context2(&output, nullptr, "matroska", outPath.c_str()) < 0 || output == nullptr){
		return Fail("can't set up the Matroska file");
	}
	int outVideo = -1, outAudio = -1;
	bool started = false;		//(the header is written, from the first file's streams)
	int64_t clipStartMs = -1;	//(the moment the clip's time 0 stands for: its first key frame)
	int64_t lastDts[2] = { INT64_MIN, INT64_MIN };
	int written = 0;
	int64_t previousEndMs = -1;	//(where the previous recording's video ended)
	int result = 0;

	for(auto& part: parts){
		// (a file that follows on from the previous one - the names are only to the second - continues
		// exactly where it ended)
		if(previousEndMs >= 0 && _abs64(part.startMs - previousEndMs) <= 2000){
			part.startMs = previousEndMs;
		}
		AVFormatContext* input = nullptr;
		if((result = avformat_open_input(&input, part.path.c_str(), nullptr, nullptr)) < 0){
			fprintf(stderr, "skipping %s (can't open it)\n", part.path.c_str());
			continue;
		}
		avformat_find_stream_info(input, nullptr);
		int inVideo = -1, inAudio = -1;
		for(unsigned i = 0; i < input->nb_streams; ++i){
			auto type = input->streams[i]->codecpar->codec_type;
			if(type == AVMEDIA_TYPE_VIDEO && inVideo < 0){
				inVideo = (int)i;
			}else if(type == AVMEDIA_TYPE_AUDIO && inAudio < 0){
				inAudio = (int)i;
			}
		}
		if(inVideo < 0){
			avformat_close_input(&input);
			continue;
		}
		if(!started){
			auto v = avformat_new_stream(output, nullptr);
			avcodec_parameters_copy(v->codecpar, input->streams[inVideo]->codecpar);
			v->codecpar->codec_tag = 0;
			outVideo = v->index;
			if(inAudio >= 0){
				auto a = avformat_new_stream(output, nullptr);
				avcodec_parameters_copy(a->codecpar, input->streams[inAudio]->codecpar);
				a->codecpar->codec_tag = 0;
				outAudio = a->index;
			}
			av_dict_set(&output->metadata, "encoder", "ODM Recorder (exported clip)", 0);
			if((result = avio_open(&output->pb, outPath.c_str(), AVIO_FLAG_WRITE)) < 0){
				avformat_close_input(&input);
				avformat_free_context(output);
				return Fail("can't create the file", result);
			}
			if((result = avformat_write_header(output, nullptr)) < 0){
				avformat_close_input(&input);
				avio_closep(&output->pb);
				avformat_free_context(output);
				return Fail("can't write the file", result);
			}
			started = true;
		}
		// the first file: from the key frame at or before the clip's start
		if(fromMs > part.startMs && clipStartMs < 0){
			auto tb = input->streams[inVideo]->time_base;
			av_seek_frame(input, inVideo, av_rescale_q(fromMs - part.startMs, { 1, 1000 }, tb), AVSEEK_FLAG_BACKWARD);
		}
		auto packet = av_packet_alloc();
		while(av_read_frame(input, packet) >= 0){
			bool isVideo = packet->stream_index == inVideo;
			bool isAudio = packet->stream_index == inAudio && outAudio >= 0;
			if(!isVideo && !isAudio){
				av_packet_unref(packet);
				continue;
			}
			auto inStream = input->streams[packet->stream_index];
			auto ts = packet->dts != AV_NOPTS_VALUE ? packet->dts : packet->pts;
			if(ts == AV_NOPTS_VALUE){
				av_packet_unref(packet);
				continue;
			}
			int64_t momentMs = part.startMs + av_rescale_q(ts, inStream->time_base, { 1, 1000 });
			if(momentMs >= toMs){
				av_packet_unref(packet);
				if(isVideo){
					break;
				}
				continue;
			}
			if(clipStartMs < 0){
				// starts at a key frame (at or before the mark)
				if(!isVideo || (packet->flags & AV_PKT_FLAG_KEY) == 0){
					av_packet_unref(packet);
					continue;
				}
				clipStartMs = momentMs;
			}
			if(momentMs < clipStartMs){
				av_packet_unref(packet);
				continue;
			}
			auto outStream = output->streams[isVideo ? outVideo : outAudio];
			// time in the clip: the moment since its start (ms), in the output's time base
			int64_t offsetMs = part.startMs - clipStartMs;
			int64_t offset = av_rescale_q(offsetMs, { 1, 1000 }, inStream->time_base);
			if(packet->pts != AV_NOPTS_VALUE){
				packet->pts += offset;
			}
			if(packet->dts != AV_NOPTS_VALUE){
				packet->dts += offset;
			}
			av_packet_rescale_ts(packet, inStream->time_base, outStream->time_base);
			int slot = isVideo ? 0 : 1;
			if(packet->dts == AV_NOPTS_VALUE){
				packet->dts = packet->pts;
			}
			if(packet->dts <= lastDts[slot]){
				packet->dts = lastDts[slot] + 1;
				if(packet->pts != AV_NOPTS_VALUE && packet->pts < packet->dts){
					packet->pts = packet->dts;
				}
			}
			lastDts[slot] = packet->dts;
			if(isVideo){
				int64_t durationMs = packet->duration > 0 ? av_rescale_q(packet->duration, outStream->time_base, { 1, 1000 }) : 33;
				previousEndMs = max(previousEndMs, momentMs + durationMs);
			}
			packet->stream_index = outStream->index;
			packet->pos = -1;
			if((result = av_interleaved_write_frame(output, packet)) < 0){
				av_packet_free(&packet);
				avformat_close_input(&input);
				av_write_trailer(output);
				avio_closep(&output->pb);
				avformat_free_context(output);
				return Fail("writing failed", result);
			}
			++written;
		}
		av_packet_free(&packet);
		avformat_close_input(&input);
	}
	if(!started){
		avformat_free_context(output);
		return Fail("none of the recordings could be read");
	}
	av_write_trailer(output);
	avio_closep(&output->pb);
	avformat_free_context(output);
	if(written == 0){
		_wremove(argv[2]);
		return Fail("there was nothing recorded between the marks");
	}
	printf("exported %d packets to %s\n", written, outPath.c_str());
	return 0;
}
