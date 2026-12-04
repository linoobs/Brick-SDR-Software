/*  clsAudioRecordPlayback.cs (Brick-SDR)

    Recording and playback of audio files were cut out of Brick-SDR. This file keeps only the small types the rest of the code
    still names (settings, meter items, the Setup page), all of them inert: nothing is recorded or played, IsBusy is always false.
    The 4000 lines of the original (NAudio, MP3, JSON, WDSP / PC-audio recording and playback) are in git history (tag backup-before-cleanup-1.4.9).
*/

using System;
using System.Collections.Generic;
using System.Globalization;

namespace BrickSDR
{
    public enum AudioRecordRxSource
    {
        ReceiverInputIQ = 0,
        ReceiverOutputAudio = 1
    }

    public enum AudioRecordTxSource
    {
        MicAudio = 0,
        TransmitterOutputIQ = 1
    }

    public enum AudioBitDepthMode
    {
        IeeeFloat32 = 0,
        Pcm32 = 1,
        Pcm24 = 2,
        Pcm16 = 3,
        Pcm8 = 4
    }

    public enum AudioDeviceDriver
    {
        MME = 0,
        WASAPI = 1
    }

    public enum PCInputSource
    {
        Both = 0,
        Left = 1,
        Right = 2
     }

    public sealed class RecordingDetails
    {
        public DateTime UtcTime { get; set; }
        public string Frequency { get; set; } = "";
        public string Mode { get; set; } = "";
        public string Band { get; set; } = "";
        //public string DDCFrequency { get; set; } = "";

        public string WavFile { get; set; } = "";
        public long? WavFileSizeBytes { get; set; }
        public DateTime? WavFileLastWriteUtc { get; set; }
        public double? PlayDurationSeconds { get; set; }

        public int SampleRate { get; set; }
        public short BitDepth { get; set; }
        public short Channels { get; set; }
        public short FormatTag { get; set; }

        public string Mp3File { get; set; } = "";
        public long? Mp3FileSizeBytes { get; set; }
    }

    public sealed class AudioDeviceInfo
    {
        public int Id { get; private set; }
        public string Name { get; private set; }
        public AudioDeviceDriver Driver { get; private set; }

        public int DeviceId
        {
            get { return Id; }
        }

        public AudioDeviceInfo(int id, string name)
        {
            Id = id;
            Name = name ?? string.Empty;
            Driver = AudioDeviceDriver.MME;
        }

        public AudioDeviceInfo(int id, string name, AudioDeviceDriver driver)
        {
            Id = id;
            Name = name ?? string.Empty;
            Driver = driver;
        }

        public override string ToString()
        {
            return DisplayName;
        }

        public string DisplayName
        {
            get
            {
                string baseName = !string.IsNullOrWhiteSpace(Name) ? Name : ("Device " + Id.ToString(CultureInfo.InvariantCulture));

                if (Driver == AudioDeviceDriver.WASAPI) return "WASAPI: " + baseName;
                if (Driver == AudioDeviceDriver.MME) return "MME: " + baseName;

                return baseName;
            }
        }
    }


    public sealed class clsAudioRecordPlayback : IDisposable
    {
        public const bool PlaybackCosineFadeEnabled = true;
        public const int PlaybackCosineFadeMs = 50;

        public event Action<bool, string, string> RecordingChanged { add { } remove { } }
        public event Action<bool, string, string, bool> PlayingChanged { add { } remove { } }
        public event Action<string, RecordingJsonModel> RecordingJsonWritten { add { } remove { } }
        public event Action<string, string, string> RecordError { add { } remove { } }
        public event Action<string, string, string> PlaybackError { add { } remove { } }

        public AudioRecordRxSource RxSource { get; set; }
        public AudioRecordTxSource TxSource { get; set; }
        public int SampleRate { get; set; } = 48000;
        public AudioBitDepthMode BitDepthMode { get; set; }
        public bool DitherEnabled { get; set; }
        public float DitherAmount { get; set; }
        public bool MoxOnPlayback { get; set; }
        public double MonoToStereoGainDb { get; set; }
        public bool GenerateMP3File { get; set; }
        public bool GenerateJSON { get; set; }
        public int InputPCDeviceID { get; set; } = -1;
        public int OutputPCDeviceID { get; set; } = -1;
        public PCInputSource PCInputSource { get; set; }

        public clsAudioRecordPlayback(Console c) { }
        public void Dispose() { }

        public void SetPlaybackSetting(string setting, bool value) { }
        public bool GetPlaybackSetting(string setting) { return false; }
        public string AudioFolder { get { return ""; } set { } }
        public int StopRecordingFreeSpacePerc { get { return 0; } set { } }
        public bool OkToRecord(string filepath, bool allowUnknown = true) { return false; }
        public List<AudioDeviceInfo> GetPcInputDevices() { return new List<AudioDeviceInfo>(); }
        public List<AudioDeviceInfo> GetPcOutputDevices() { return new List<AudioDeviceInfo>(); }
        public bool DeleteRecording(string full_path, out string error, bool delete_containing_folder_if_empty = false) { error = "recording was removed"; return false; }
        public bool GetJSONDetailsFromFile(string full_path_file, out RecordingJsonModel json_data) { json_data = null; return false; }
        public string RecordToFileFromWDSP(string record_id, string full_path, int wfw_id, out string error, bool remove_if_file_exists = false, RecordingDetails details = null, bool ignore_temp_changes = false) { error = "recording was removed"; return null; }
        public string RecordToFileFromPCAudio(string record_id, string full_path, int pcAudioDeviceInputId, out string error, bool remove_if_file_exists = false, RecordingDetails details = null) { error = "recording was removed"; return null; }
        public double WDSPTXAudioGainInDb { get { return 0.0; } set { } }
        public float PCInputGain { get { return 1f; } set { } }
        public float PCOutputGain { get { return 1f; } set { } }
        public bool StopRecord(out string error) { error = null; return false; }
        public bool CanBePlayed(string filepath) { return false; }
        public bool PlayFileViaWDSP(string play_id, string full_path, int wfw_id, out string error, double adjustGain_dB = 0, bool ignore_temp_changes = false) { error = "playback was removed"; return false; }
        public bool PlayFileViaPCAudio(string play_id, string full_path, int pcAudioDeviceOutputId, out string error) { error = "playback was removed"; return false; }
        public bool IsPlaying { get { return false; } }
        public bool IsRecording { get { return false; } }
        public bool IsWDSPBusy { get { return false; } }
        public bool IsBusy { get { return false; } }
        public bool StopPlayback(out string error) { error = null; return false; }

        public sealed class RecordingJsonModel
        {
            public string utc_time { get; set; } = "";
            public string frequency { get; set; } = "";
            public string mode { get; set; } = "";
            public string band { get; set; } = "";
            public string wav_file { get; set; } = "";
            public long wav_file_size_bytes { get; set; } = 0;
            public string wav_file_last_write_utc { get; set; } = "";
            public double play_duration_seconds { get; set; } = 0.0;
            public int sample_rate { get; set; }
            public short bit_depth { get; set; }
            public short channels { get; set; }
            public short format_tag { get; set; }
            public string tag_description { get; set; } = "";
            public string mp3_file { get; set; } = "";
            public long mp3_file_size_bytes { get; set; } = 0;
        }
    }
}
