
using Sandbox.Engine;

namespace Sandbox.Audio;

/// <summary>
/// A mix frame size is 512 samples
/// A second is made up of 44100 samples
/// This means one frame is about 11.6ms
/// So as long as mixing takes less than 10ms we're okay
/// </summary>
internal static partial class AudioEngine
{
	public static bool IsValid => AudioOutput.IsOpen;

	/// <summary>
	/// SDL converts the stereo mix to the playback device layout.
	/// </summary>
	public const int ChannelCount = 2;

	/// <summary>
	/// How many seconds one sample lasts
	/// </summary>
	public static float SecondsPerSample => 1.0f / SamplingRate;

	/// <summary>
	/// The engine's output sampling rate. This doesn't change.
	/// </summary>
	public const float SamplingRate = 44100.0f; // MIX_DEFAULT_SAMPLING_RATE

	/// <summary>
	/// Frames per mix buffer.
	/// </summary>
	public const int MixBufferSize = 512; // MIX_BUFFER_SIZE


	[ConVar( "voice_loopback", ConVarFlags.Protected )]
	public static bool VoiceLoopback { get; set; } = false;

	static AudioEngine()
	{
		DspFactory.CreateBuiltIn();
	}

	/// <summary>
	/// The loading screen is up.
	/// </summary>
	internal static bool Loading => loading;
	static volatile bool loading;

	/// <summary>
	/// Loading stalls the managed mixer for whole garbage collections, so keep enough mixed ahead to play through them.
	/// Back to the device's usual lead when loading ends.
	/// </summary>
	internal static void SetLoading( bool value ) => loading = value;

	public static void ClearBuffer() => AudioOutput.ClearBuffer();

	[ConVar( "snd_mute", ConVarFlags.Saved )]
	public static bool Mute { get; set; }

	[ConVar( "snd_mute_editor", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Mute audio while running in the editor" )]
	public static bool EditorMute { get; set; }

	[ConVar( "snd_mute_losefocus", ConVarFlags.Saved )]
	public static bool MuteLoseFocus { get; set; }

	/// <summary>
	/// Whether audio output should be muted for the current process and focus state.
	/// </summary>
	internal static bool ShouldMute( bool isEditor, bool isAppActive )
		=> Mute || (isEditor && EditorMute) || (MuteLoseFocus && !isAppActive);

	/// <summary>
	/// Called every frame. 
	/// </summary>
	internal static void Tick()
	{
		AudioOutput.Update( ShouldMute( Application.IsEditor, WindowInput.IsAppActive() ), RealTime.Delta );

		Game.Music.Tick();
	}
}
