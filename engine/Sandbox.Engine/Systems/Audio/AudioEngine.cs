
using NativeEngine;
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
	public static bool IsValid => g_pAudioDevice.IsValid();

	/// <summary>
	/// How many output channels do we have? Generally 2, but if they have a 7.1 setup it can be more.
	/// </summary>
	public static int ChannelCount { get; private set; } = 2;

	/// <summary>
	/// How many seconds one sample lasts
	/// </summary>
	public static float SecondsPerSample => 1.0f / SamplingRate;

	/// <summary>
	/// The engine's output sampling rate. This doesn't change.
	/// </summary>
	public static float SamplingRate => 44100.0f; // MIX_DEFAULT_SAMPLING_RATE

	/// <summary>
	/// The size of one 
	/// </summary>
	public static int MixBufferSize => 512; // MIX_BUFFER_SIZE


	[ConVar( "voice_loopback", ConVarFlags.Protected )]
	public static bool VoiceLoopback { get; set; } = false;

	static AudioEngine()
	{
		if ( Application.IsUnitTest && (!Application.IsInitialized || !IsValid) )
			return;

		if ( IsValid )
		{
			ChannelCount = (int)g_pAudioDevice.ChannelCount();
		}

		DspFactory.CreateBuiltIn();
	}

	static bool mixAheadChanged;

	[ConVar( "snd_mixahead_ms", ConVarFlags.Saved | ConVarFlags.Protected, Min = 0, Max = 500, Help = "Milliseconds of audio to queue during gameplay. 0 uses the device default. Higher values can cover stalls at the cost of sound latency." )]
	internal static int MixAheadMilliseconds
	{
		get;
		set
		{
			field = Math.Clamp( value, 0, 500 );
			mixAheadChanged = true;
		}
	}

	/// <summary>
	/// Loading stalls the managed mixer for whole garbage collections, so keep enough mixed ahead to play through them.
	/// Restore the gameplay lead when loading ends.
	/// </summary>
	internal static void SetLoading( bool loading )
	{
		if ( Application.IsUnitTest && !Application.IsInitialized ) return;
		if ( !IsValid ) return;

		g_pAudioDevice.SetMixAhead( loading ? 0.5f : MixAheadMilliseconds / 1000f );
		mixAheadChanged = false;
	}

	public static void ClearBuffer()
	{
		if ( !IsValid )
			return;

		g_pAudioDevice.ClearBuffer();
	}

	[ConVar( "snd_mute", ConVarFlags.Saved )]
	public static bool Mute { get; set; }

	[ConVar( "snd_mute_losefocus", ConVarFlags.Saved )]
	public static bool MuteLoseFocus { get; set; }

	/// <summary>
	/// Called every frame. 
	/// </summary>
	internal static void Tick()
	{
		if ( !g_pAudioDevice.IsValid() )
			return;

		// calling g_pAudioDevice.MuteDevice actually starts the audio system for the first time.
		// if we never call it, the audio system will never start.

		var mute = Mute || (MuteLoseFocus && !WindowInput.IsAppActive());
		g_pAudioDevice.MuteDevice( mute );

		if ( mixAheadChanged )
			SetLoading( LoadingScreen.IsVisible );

		Game.Music.Tick();
	}
}
