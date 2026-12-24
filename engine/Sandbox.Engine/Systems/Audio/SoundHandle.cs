using Sandbox.Audio;
using System.Collections.Generic;
using System.IO;

namespace Sandbox;

/// <summary>
/// A handle to a sound that is currently playing. You can use this to control the sound's position, volume, pitch etc.
/// </summary>
[Expose]
public partial class SoundHandle : IValid, IDisposable
{
	static readonly HashSet<SoundHandle> active = new();


	internal AudioSampler sampler;

	int _ticks;
	Transform _transform = Transform.Zero;

	static SoundHandle _empty;

	/// <summary>Source room reverb estimate. Written by SoundSimulationSystem on the main thread.</summary>
	internal ReverbSnapshot SourceRoom { get; set; }
	internal int OcclusionPhase { get; set; } = -1;
	internal int DiffractionTick;

	/// <summary>
	/// RealTime that this sound was created
	/// </summary>
	internal readonly float _CreatedTime;

	static long _created;

	/// <summary>Order of creation, newest highest. Breaks ties between voices of equal priority.</summary>
	internal readonly long _createdIndex = System.Threading.Interlocked.Increment( ref _created );

	/// <summary>How loud this sound is at its loudest listener, ranked against the other sounds on its mixer for a voice.</summary>
	internal float VoicePriority { get; private set; }

	/// <summary>The last snapshot this held a voice in.</summary>
	internal long VoiceSnapshot { get; set; }

	/// <summary>Holds one of its mixer's voices in the last snapshot.</summary>
	internal bool HasVoice => VoiceSnapshot != 0 && VoiceSnapshot == Audio.MixingThread.LastSnapshot;

	bool _ranked;

	/// <summary>Mix thread: sampled at least once, heard or not. Its first buffer plays as it starts, after that it fades in.</summary>
	internal bool Started;

	/// <summary>Mix thread: gain this was last mixed at, 0 once it lost its voice and was faded out.</summary>
	internal float VoiceGain;

	/// <summary>
	/// Mix thread: faded to silence and mixed once more on silence, so the effects (binaural, filters) played out what they
	/// carry into the next buffer. Only then can the voice stop being mixed without a click.
	/// </summary>
	internal volatile bool Silent = true;

	/// <summary>
	/// An empty, do nothing sound, that we can return to avoid NREs
	/// </summary>
	internal static SoundHandle Empty
	{
		get
		{
			if ( _empty is null )
			{
				_empty = new SoundHandle();
			}

			return _empty;
		}
	}


	/// <summary>
	/// Position of the sound.
	/// </summary>
	public Vector3 Position
	{
		get => _transform.Position;
		set => _transform.Position = value;
	}

	/// <summary>
	/// The direction the sound is facing
	/// </summary>
	public Rotation Rotation
	{
		get => _transform.Rotation;
		set => _transform.Rotation = value;
	}

	/// <summary>
	/// This sound's transform
	/// </summary>
	public Transform Transform
	{
		get => _transform;
		set => _transform = value;
	}

	/// <summary>
	/// Volume of the sound.
	/// </summary>
	public float Volume { get; set; } = 1.0f;

	/// <summary>
	/// A debug name to help identify the sound
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// How 3d the sound should be. 0 means no 3d, 1 means fully
	/// </summary>
	[Range( 0, 1 )]
	public float SpacialBlend { get; set; } = 1.0f;

	/// <summary>
	/// How many units the sound can be heard from. Past this it isn't considered at all.
	/// </summary>
	public float Distance { get; set; } = 15_000f;

	/// <summary>
	/// How the volume falls off with distance. Setting a custom <see cref="Falloff"/> curve switches this to <see cref="SoundFalloffMode.Curve"/>.
	/// </summary>
	public SoundFalloffMode FalloffMode { get; set; } = SoundFalloffMode.Physical;

	/// <summary>
	/// For <see cref="SoundFalloffMode.Physical"/>: the radius around the source at full volume, roughly the size of the source.
	/// Beyond it the volume halves every time the distance doubles, so a bigger value also carries further.
	/// 0 picks one from <see cref="Distance"/>, matching how sounds fell off before.
	/// </summary>
	public float MinDistance { get; set; }

	Curve _falloff = Audio.SoundFalloff.ClassicCurve;

	/// <summary>
	/// The falloff curve for <see cref="SoundFalloffMode.Curve"/>, from the source (0) to <see cref="Distance"/> (1).
	/// </summary>
	public Curve Falloff
	{
		get => _falloff;
		set
		{
			_falloff = value;
			if ( !Audio.SoundFalloff.IsClassic( value ) ) FalloffMode = SoundFalloffMode.Curve;
		}
	}

	/// <summary>
	/// The fadeout curve for when the sound stops.
	/// </summary>
	public Curve Fadeout { get; set; } = new Curve( new( 0, 1 ), new( 1, 0 ) );

	/// <summary>
	/// The fadein curve for when the sound starts.
	/// </summary>
	public Curve Fadein { get; set; } = new Curve( new( 0, 0 ), new( 1, 1 ) );


	[Obsolete( "This is not used anymore" )]
	public float Decibels { get; set; } = 70.0f;

	/// <summary>
	/// Pitch of the sound.
	/// </summary>
	public float Pitch { get; set; } = 1.0f;

	/// <summary>
	/// How strongly the sound shifts in pitch when it and the listener move toward or away from each other (Doppler).
	/// 1 is physical, 0 turns it off.
	/// </summary>
	public float DopplerScale { get; set; } = 1.0f;

	VelocityTracker _motion;

	/// <summary>
	/// Whether the sound is currently playing or not.
	/// </summary>
	public bool IsPlaying => !IsStopped;

	/// <summary>
	/// Whether the sound is currently paused or not.
	/// </summary>
	public bool Paused { get; set; } = false;

	/// <summary>
	/// Sound is done
	/// </summary>
	public bool Finished { get; set; }

	/// <summary>
	/// Enable reverb simulation for this sound (reflections/late reverb).
	/// </summary>
	public bool ReverbEnabled { get; set; } = true;

	/// <summary>Legacy alias for <see cref="ReverbEnabled"/>.</summary>
	[Obsolete( "Use ReverbEnabled instead." )]
	public bool Reflections
	{
		get => ReverbEnabled;
		set => ReverbEnabled = value;
	}

	/// <summary>
	/// Allow this sound to be occluded by geometry etc
	/// </summary>
	public bool OcclusionEnabled { get; set; } = true;

	/// <summary>Legacy alias for <see cref="OcclusionEnabled"/>.</summary>
	[Obsolete( "Use OcclusionEnabled instead." )]
	public bool Occlusion
	{
		get => OcclusionEnabled;
		set => OcclusionEnabled = value;
	}

	/// <summary>
	/// Legacy occlusion radius setting. No longer used by the simulation.
	/// </summary>
	[Obsolete( "OcclusionRadius is no longer used by the simulation." ), Hide]
	public float OcclusionRadius { get; set; } = 32.0f;

	/// <summary>
	/// Should the sound fade out over distance
	/// </summary>
	public bool DistanceAttenuation { get; set; } = true;

	/// <summary>
	/// How much this sound contributes to room reverb. 1 = full reverb, 0 = completely dry.
	/// </summary>
	public float Reverb { get; set; } = 1.0f;

	/// <summary>
	/// Should the sound get absorbed by air, so it sounds different at distance
	/// </summary>
	public bool AirAbsorption { get; set; } = true;

	/// <summary>
	/// Legacy transmission toggle. Transmission is now derived from occlusion and material response.
	/// </summary>
	[Obsolete( "Transmission is derived from occlusion and material response." ), Hide]
	public bool Transmission { get; set; } = true;

	/// <summary>
	/// Which mixer do we want to write to
	/// </summary>
	public Mixer TargetMixer { get; set; }

	/// <summary>
	/// Marks this sound as voice/speech audio (e.g., from VoiceComponent).
	/// Voice sounds use cheaper HRTF interpolation since they don't benefit from bilinear filtering.
	/// </summary>
	internal bool IsVoice { get; set; }

	/// <summary>
	/// How many samples per second?
	/// </summary>
	public int SampleRate { get; private set; }

	/// <summary>
	/// Keep playing silently for a second or two, to finish reverb effect
	/// </summary>
	internal RealTimeUntil TimeUntilFinished { get; set; }

	/// <summary>
	/// Keep playing until faded out
	/// </summary>
	internal RealTimeUntil TimeUntilFaded { get; set; }

	/// <summary>
	/// Time remaining until the fade-in completes
	/// </summary>
	internal RealTimeUntil TimeUntilFadedIn { get; set; }

	/// <summary>
	/// Have we started fading out?
	/// </summary>
	internal bool IsFadingOut { get; set; }

	/// <summary>
	/// Are we currently fading in?
	/// </summary>
	internal bool IsFadingIn { get; set; }

	/// <summary>
	/// True if the sound has been stopped
	/// </summary>
	public bool IsStopped => !IsValid;

	[Obsolete( "Use Time instead" )]
	public float ElapsedTime => Time;

	Task<bool> loading;
	float? seekBeforeLoad;
	int _pendingSeekSample = -1;
	int _lastSamplePosition;

	/// <summary>
	/// The current time of the playing sound in seconds.
	/// Note: for some formats seeking may be expensive, and some may not support it at all.
	/// </summary>
	public float Time
	{
		get
		{
			if ( IsStopped ) return 0.0f;
			if ( sampler is null ) return seekBeforeLoad ?? 0.0f;

			return SampleRate > 0 ? System.Threading.Volatile.Read( ref _lastSamplePosition ) / (float)SampleRate : 0.0f;
		}
		set
		{
			if ( !float.IsFinite( value ) || IsStopped ) return;
			if ( sampler is null )
			{
				seekBeforeLoad = Math.Max( value, 0 );
				return;
			}

			int sample = (int)Math.Clamp( (double)value * SampleRate, 0, int.MaxValue );
			// Publish the seek intent first so a mix in-flight picks it up; reflect it immediately on the getter.
			System.Threading.Interlocked.Exchange( ref _pendingSeekSample, sample );
			System.Threading.Volatile.Write( ref _lastSamplePosition, sample );
		}
	}

	/// <summary>Mix-thread: apply any pending seek, sample, then publish the position back to the main thread.</summary>
	internal void SampleWithSeek( AudioSampler s, float pitch, bool mixSamples )
	{
		int pending = System.Threading.Interlocked.Exchange( ref _pendingSeekSample, -1 );
		if ( pending >= 0 ) s.SamplePosition = pending;

		var samplePosition = s.Sample( pitch, mixSamples );

		if ( System.Threading.Volatile.Read( ref _pendingSeekSample ) < 0 )
		{
			System.Threading.Volatile.Write( ref _lastSamplePosition, samplePosition );
		}
	}

	public void Stop( float fadeTime = 0.0f )
	{
		if ( Finished || IsFadingOut ) return;

		if ( fadeTime > 0.0f )
		{
			TimeUntilFaded = fadeTime;
			IsFadingOut = true;

			return;
		}

		Finished = true;
	}

	/// <summary>
	/// Place the listener at 0,0,0 facing 1,0,0.
	/// </summary>
	public bool ListenLocal { get; set; }

	/// <summary>
	/// If true, then this sound won't be played unless voice_loopback is 1. The assumption is that it's the 
	/// local user's voice. Amplitude and visme data will still be available!
	/// </summary>
	public bool Loopback { get; set; }

	/// <summary>
	/// Measure of audio loudness.
	/// </summary>
	public float Amplitude { get; set; }

	volatile bool _destroyed;

	/// <summary>
	/// Weak reference to the scene, so we don't prevent GC of the scene
	/// when sound handles are held in static queues.
	/// </summary>
	private readonly WeakReference<Scene> _sceneRef;

	/// <summary>
	/// Scene this sound belongs to. May return null if the scene has been collected.
	/// </summary>
	internal Scene Scene => _sceneRef is not null && _sceneRef.TryGetTarget( out var scene ) ? scene : null;

	readonly float delay;

	internal SoundHandle( SoundFile soundFile, PcmSource source, float delay )
	{
		ThreadSafe.AssertIsMainThread();

		this.delay = delay;
		SoundFile = soundFile;
		_sceneRef = new WeakReference<Scene>( Game.ActiveScene );

		if ( source is not null )
		{
			SampleRate = source.Rate;
			sampler = new AudioSampler( source );
			sampler.DelayOrSkipSamples( (int)(delay * SampleRate) );
		}
		else
		{
			TryCreateSampler();
		}

		active.Add( this );
		_CreatedTime = RealTime.Now;
	}

	// an empty soundhandle
	internal SoundHandle()
	{
		SampleRate = 48000;
		_destroyed = true;
		_CreatedTime = RealTime.Now;
	}

	/// <summary>
	/// Return true if this has no mixer specified, so will use the default mixer
	/// </summary>
	/// <returns></returns>
	internal bool WantsDefaultMixer() => TargetMixer is null;

	/// <summary>
	/// Return true if we want to play on this mixer. Will return true if we have no
	/// mixer specified, and the provided mixer is the default.
	/// </summary>
	internal bool IsTargettingMixer( Mixer mixer )
	{
		if ( _destroyed ) return false;
		if ( WantsDefaultMixer() && Mixer.Default == mixer ) return true;
		if ( TargetMixer is null ) return false;
		if ( string.IsNullOrEmpty( mixer.Name ) ) return false;

		// Compare names instead of mixers, because they may have deserialized etc
		return TargetMixer.Name == mixer.Name;
	}

	/// <summary>
	/// Gets the effective mixer this sound will play on.
	/// Returns the TargetMixer if set, otherwise the default mixer.
	/// </summary>
	internal Mixer GetEffectiveMixer()
	{
		if ( _destroyed ) return null;
		return TargetMixer ?? Mixer.Default;
	}

	/// <summary>
	/// Returns true if this sound is ready to be mixed.
	/// </summary>
	internal bool CanBeMixed()
	{
		if ( !IsValid ) return false;
		if ( sampler is null ) return false;
		if ( Finished ) return false;
		return true;
	}

	public bool IsValid => !_destroyed;

	void TryCreateSampler()
	{
		if ( sampler is not null )
			return;

		if ( SoundFile is null || Finished ) return;
		// Each play observes its own result, even if a later play retries a failed read.
		var load = loading ??= SoundFile.LoadAsync();
		if ( !load.IsCompleted ) return;
		loading = null;
		if ( !load.IsCompletedSuccessfully || !load.Result || SoundFile.CreateVoice() is not { } source )
		{
			Finished = true;
			return;
		}

		SampleRate = source.Rate;
		sampler = new AudioSampler( source );
		sampler.DelayOrSkipSamples( (int)(delay * SampleRate) );
		if ( seekBeforeLoad is { } time ) Time = time;
	}

	public void Dispose()
	{
		if ( _destroyed )
			return;

		_destroyed = true;

		DisposeSources();

		Audio.MixingThread.QueueSamplerDisposal( sampler );
		sampler = null;

		active.Remove( this );

		LipSync.Release();
	}

	~SoundHandle()
	{
		MainThread.QueueDispose( this );
	}

	/// <summary>Cheap per-frame update: dispose if finished, otherwise follow parent.</summary>
	internal bool PreTick()
	{
		if ( _destroyed ) return false;
		if ( Finished ) { Dispose(); return false; }
		if ( Paused ) return false;

		// A sound in a scene that's been destroyed has no listener left to hear it. Let it go: its voices would hold the
		// scene, and the next snapshot built from its weak reference would find it alive again, for as long as it plays
		// (for ever with no audio device, which is what finishes sounds)
		if ( !ListenLocal && Scene is { IsValid: false } ) { Dispose(); return false; }

		// Local sounds include overlay UI and shared music, which outlive the scene.
		if ( !ListenLocal && Scene?.IsSuspended == true ) return false;
		UpdateFollower();
		return true;
	}

	/// <summary>Full per-frame update; runs only for handles that survived voice culling.</summary>
	internal void TickForSnapshot( IReadOnlyList<Listener> removedListeners )
	{
		if ( _destroyed ) return;
		TryCreateSampler();
		UpdateSources( removedListeners );
		_ticks++;
	}

	/// <summary>
	/// Called to push changes to a sound immediately, rather than waiting for the next tick.
	/// You should call this if you make changes to a sound.
	/// </summary>
	[System.Obsolete( "This no longer needs to exist" )]
	public void Update()
	{

	}

	// Reused scratch list to avoid allocations in Shutdown/StopAll.
	static readonly List<SoundHandle> _tickList = new();

	internal static void StopAll( float fade, Mixer mixer = null )
	{
		_tickList.Clear();
		_tickList.AddRange( active );
		foreach ( var handle in _tickList )
		{
			if ( mixer is not null && handle.TargetMixer != mixer ) continue;
			if ( handle.IsValid ) handle.Stop( fade );
		}
	}

	internal static void Shutdown()
	{
		// Snapshot active so Dispose() can safely remove from the set during iteration.
		_tickList.Clear();
		_tickList.AddRange( active );
		active.Clear();

		foreach ( var handle in _tickList )
		{
			if ( !handle.IsValid ) continue;
			handle.Dispose();
		}
	}

	internal static void StopAllWithParent( GameObject parent, float fade )
	{
		_tickList.Clear();
		_tickList.AddRange( active );
		foreach ( var handle in _tickList )
		{
			if ( handle.Parent != parent ) continue;
			if ( handle.IsValid ) handle.Stop( fade );
		}
	}

	// The reload path frees the native source as soon as this returns, and Stop() only sets
	// Finished, so tear the handles down here instead of leaving the mixers alive.
	internal static void StopAll( SoundFile file )
	{
		var disposedAny = false;

		_tickList.Clear();
		_tickList.AddRange( active );
		foreach ( var handle in _tickList )
		{
			if ( handle.SoundFile != file ) continue;
			if ( !handle.IsValid ) continue;

			handle.Dispose();
			disposedAny = true;
		}

		// Draining takes the mix lock, so only pay for it when something was playing
		if ( disposedAny )
		{
			Audio.MixingThread.DrainDisposals();
		}
	}

	public static void GetActive( List<SoundHandle> handles )
	{
		foreach ( var handle in active )
		{
			if ( !handle.IsValid() ) continue;
			if ( handle._ticks == 0 ) continue;
			if ( handle.Paused ) continue;

			handles.Add( handle );
		}
	}

	/// <summary>Copy every entry from the active set without filtering.</summary>
	internal static void CopyActiveUnfiltered( List<SoundHandle> handles )
	{
		foreach ( var handle in active ) handles.Add( handle );
	}

	float FadeVolume()
	{
		var fadeVolume = 1.0f;
		if ( IsFadingOut ) fadeVolume *= Fadeout.EvaluateDelta( (float)TimeUntilFaded.Fraction );
		if ( IsFadingIn ) fadeVolume *= Fadein.EvaluateDelta( (float)TimeUntilFadedIn.Fraction );
		return fadeVolume;
	}

	/// <summary>
	/// A game's sounds play on unheard behind the loading screen: heard there, they'd come before the game is seen.
	/// </summary>
	internal bool Unheard => Audio.AudioEngine.Loading && !ListenLocal && Scene is { } scene && scene == Game.ActiveScene;

	/// <summary>
	/// Rank this sound for one of its mixer's voices by how loud it is at its nearest listener. Occlusion isn't counted: it's
	/// only simulated for sounds with a voice, so it would hold the others at whatever it was when they lost theirs. Nor is a
	/// fade in, which would hold a new sound back until it's half way in. One that held a voice in the last snapshot, or is
	/// new, counts 2 dB louder, so sounds of about the same loudness don't keep trading.
	/// </summary>
	internal void UpdateVoicePriority( List<Audio.ListenerState> listeners, long snapshot )
	{
		var gain = Volume;
		if ( IsFadingOut ) gain *= Fadeout.EvaluateDelta( (float)TimeUntilFaded.Fraction );

		var scene = Scene;
		if ( !ListenLocal && scene is not null && DistanceAttenuation )
		{
			var loudest = 0f;
			foreach ( var ls in listeners )
			{
				if ( ls.Scene != scene ) continue;
				loudest = MathF.Max( loudest, SoundFalloff.Gain( FalloffMode, Falloff, MinDistance, Distance, Position.Distance( ls.MixTransform.Position ) ) );
			}
			gain *= loudest;
		}

		if ( !_ranked || VoiceSnapshot == snapshot - 1 ) gain *= 1.25f;
		_ranked = true;
		VoicePriority = gain;
	}

	internal Audio.VoiceState BuildVoiceState( Audio.VoiceFrameSnapshot snap, bool losingVoice )
	{
		var fadeVolume = FadeVolume();

		var isLocal = ListenLocal || Scene is null;
		var sourceOffset = snap.AllModels.Count;

		if ( isLocal )
		{
			snap.AllModels.Add( _acousticModel );
			snap.AllParams.Add( _acousticModel?.GetParams() ?? default );
			snap.AllBinaurals.Add( _binauralEffect );
		}
		else
		{
			for ( var i = 0; i < snap.Listeners.Count; i++ )
			{
				var listener = snap.Listeners[i].Listener;
				var src = GetDirectSoundModel( listener );
				snap.AllModels.Add( src );
				snap.AllParams.Add( src?.GetParams() ?? default );
				snap.AllBinaurals.Add( GetBinaural( listener ) );
			}
		}

		// One pitch per voice, so the Doppler shift follows the first listener in the sound's scene. Not for streams (voice
		// chat, video, music): they have to be read as fast as they arrive.
		var pitch = Pitch;
		if ( !isLocal && !IsVoice && SoundFile is not null )
		{
			_motion.Update( Position, RealTime.NowDouble );

			// Wait until the sound has a velocity so a new sound moving with the listener starts on pitch.
			if ( _motion.Known )
			{
				float dopplerScale = SoundSimulationSystem.snd_simulation_enable ? DopplerScale * (GetEffectiveMixer()?.Doppler ?? 1f) : 0f;
				foreach ( var listener in snap.Listeners )
				{
					if ( listener.Scene != Scene ) continue;
					pitch *= Audio.Doppler.Factor( Position, _motion.Velocity, listener.MixTransform.Position, listener.Listener.Motion.Velocity, dopplerScale );
					break;
				}
			}
		}

		return new Audio.VoiceState
		{
			Sampler = sampler,
			Pitch = pitch,
			Volume = Volume,
			FadeVolume = fadeVolume,
			IsFadingOut = IsFadingOut,
			FadeOutTimer = TimeUntilFaded,
			IsFadingIn = IsFadingIn,
			FadeInTimer = TimeUntilFadedIn,
			ListenLocal = isLocal,
			Loopback = Loopback,
			IsVoice = IsVoice,
			SpacialBlend = SpacialBlend,
			Position = Position,
			// Only a voice heard in its scene reads it: a local one would keep a scene that's gone
			Scene = isLocal ? null : Scene,
			TargetMixer = TargetMixer,
			LosingVoice = losingVoice,
			SourceOffset = sourceOffset,
			SourceCount = snap.AllModels.Count - sourceOffset,
			HasLipSync = LipSync.Enabled,
			LipSync = LipSync,
			Handle = this,
			HasReverb = !isLocal,
			ReverbRoom = ReverbEnabled && !isLocal ? SourceRoom : default,
		};
	}

	/// <summary>
	/// Sample-only voice for a handle that lost the per-mixer priority race. SampleVoices still
	/// advances the sampler; Mixer.ShouldPlay rejects SourceCount == 0 so it never gets mixed.
	/// </summary>
	internal Audio.VoiceState BuildSampleOnlyVoiceState()
	{
		// One still loading needs its sampler to play on, and to finish, without a voice
		if ( !_destroyed ) TryCreateSampler();

		return new Audio.VoiceState
		{
			Sampler = sampler,
			Pitch = Pitch,
			Loopback = Loopback,
			IsVoice = IsVoice,
			TargetMixer = TargetMixer,
			SourceOffset = 0,
			SourceCount = 0,
			Handle = this,
			IsFadingOut = IsFadingOut,
			FadeOutTimer = TimeUntilFaded,
			IsFadingIn = IsFadingIn,
			FadeInTimer = TimeUntilFadedIn,
		};
	}

}
