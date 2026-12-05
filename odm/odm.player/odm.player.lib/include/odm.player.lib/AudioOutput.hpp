#pragma once
#include <windows.h>
#include <mmsystem.h>
#include <vector>
#include <cstdint>

namespace onvifmp{
	using namespace std;

	///<summary>Plays a camera's live audio (16-bit PCM) on the default sound device, a little
	///behind real time: it waits until about 120 ms are queued before it starts, and drops what
	///comes in while far more is waiting, so the delay stays short however the camera's clock and
	///the sound card's drift apart. When it runs dry (packets arriving in bursts, as over Wi-Fi)
	///it waits for 40 ms more each time, up to 400 ms, so a jittery stream settles down instead of
	///stuttering.</summary>
	class AudioOutput{
	public:
		AudioOutput(){
			wave = nullptr;
			sampleRate = channels = 0;
			blockFrames = filled = next = 0;
			paused = true;
			startBlocks = minStartBlocks;
			underruns = dropped = 0;
			for(int i = 0; i < blockCount; ++i){
				ZeroMemory(&headers[i], sizeof(headers[i]));
			}
		}
		~AudioOutput(){
			Close();
		}

		bool IsOpen(int sampleRate, int channels) const{
			return wave != nullptr && this->sampleRate == sampleRate && this->channels == channels;
		}

		///<summary>opens the default sound device for this format (closing what was open)</summary>
		bool Open(int sampleRate, int channels){
			Close();
			WAVEFORMATEX format = {};
			format.wFormatTag = WAVE_FORMAT_PCM;
			format.nChannels = (WORD)channels;
			format.nSamplesPerSec = sampleRate;
			format.wBitsPerSample = 16;
			format.nBlockAlign = (WORD)(channels * 2);
			format.nAvgBytesPerSec = sampleRate * format.nBlockAlign;
			if(waveOutOpen(&wave, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL) != MMSYSERR_NOERROR){
				wave = nullptr;
				return false;
			}
			this->sampleRate = sampleRate;
			this->channels = channels;
			blockFrames = max(1, sampleRate * blockMilliseconds / 1000);
			for(int i = 0; i < blockCount; ++i){
				data[i].assign((size_t)blockFrames * channels, 0);
				ZeroMemory(&headers[i], sizeof(headers[i]));
				headers[i].lpData = (LPSTR)data[i].data();
				headers[i].dwBufferLength = (DWORD)(data[i].size() * sizeof(int16_t));
				waveOutPrepareHeader(wave, &headers[i], sizeof(headers[i]));
				headers[i].dwFlags |= WHDR_DONE;		//(free to fill)
			}
			filled = next = 0;
			waveOutPause(wave);
			paused = true;
			return true;
		}

		///<summary>queues interleaved samples, at a volume of 0-100 (on a curve that sounds even)</summary>
		void Play(const int16_t* samples, int frames, int volume){
			if(wave == nullptr){
				return;
			}
			int gain = volume * volume;					//(out of 10000)
			while(frames > 0){
				auto block = data[next].data() + (size_t)filled * channels;
				int n = min(frames, blockFrames - filled);
				for(int i = 0; i < n * channels; ++i){
					block[i] = (int16_t)(samples[i] * gain / 10000);
				}
				samples += n * channels;
				frames -= n;
				filled += n;
				if(filled == blockFrames){
					Submit();
				}
			}
		}

		///<summary>stops at once and forgets what was queued (e.g. on mute)</summary>
		void Stop(){
			if(wave == nullptr){
				return;
			}
			waveOutReset(wave);
			waveOutPause(wave);
			paused = true;
			filled = 0;
		}

		void Close(){
			if(wave == nullptr){
				return;
			}
			waveOutReset(wave);
			for(int i = 0; i < blockCount; ++i){
				waveOutUnprepareHeader(wave, &headers[i], sizeof(headers[i]));
			}
			waveOutClose(wave);
			wave = nullptr;
			sampleRate = channels = 0;
		}

	private:
		static const int blockMilliseconds = 40;
		static const int blockCount = 16;
		static const int minStartBlocks = 3;		//(queued before playing starts: 120 ms at first,
		static const int maxStartBlocks = 10;		// growing after each underrun to at most 400 ms)
		static const int extraBlocks = 5;			//(queued at most: 200 ms beyond that; more is dropped)

		HWAVEOUT wave;
		WAVEHDR headers[blockCount];
		vector<int16_t> data[blockCount];
		int sampleRate, channels;
		int blockFrames;		//(frames in a block)
		int filled;				//(frames in the block being filled)
		int next;				//(the block being filled)
		bool paused;			//(waiting for startBlocks to be queued)
		int startBlocks;

	public:
		int underruns;			//(times it ran dry, for the log)
		int dropped;			//(blocks dropped for being too far behind, for the log)
		int StartMilliseconds() const{ return startBlocks * blockMilliseconds; }

	private:

		int Queued() const{
			int queued = 0;
			for(int i = 0; i < blockCount; ++i){
				if((headers[i].dwFlags & WHDR_DONE) == 0){
					++queued;
				}
			}
			return queued;
		}

		void Submit(){
			filled = 0;
			int queued = Queued();
			if(queued >= startBlocks + extraBlocks){
				++dropped;
				return;								//(too far behind: drop this block)
			}
			if(queued == 0 && !paused){
				waveOutPause(wave);					//(ran dry: wait for a few blocks again, one more than before)
				paused = true;
				++underruns;
				startBlocks = min(maxStartBlocks, startBlocks + 1);
			}
			//(blocks play in order, and fewer than blockCount are queued, so this one has played)
			auto& header = headers[next];
			header.dwFlags &= ~WHDR_DONE;
			if(waveOutWrite(wave, &header, sizeof(header)) != MMSYSERR_NOERROR){
				header.dwFlags |= WHDR_DONE;
				return;
			}
			next = (next + 1) % blockCount;
			if(paused && queued + 1 >= startBlocks){
				waveOutRestart(wave);
				paused = false;
			}
		}
	};
}
