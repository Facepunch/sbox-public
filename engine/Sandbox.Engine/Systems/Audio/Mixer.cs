using Sandbox.Utility;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox.Audio;

/// <summary>
/// Takes a bunch of sound, changes its volumes, mixes it together, outputs it
/// </summary>
[Expose]
public partial class Mixer
{
	/// <summary>
	/// Allows monitoring of the output of the mixer
	/// </summary>
	[Hide]
	public AudioMeter Meter { get; } = new AudioMeter();

	/// <summary>
	/// Unique identifier for this object, for lookup, deserialization etc
	/// </summary>
	[Hide]
	public Guid Id { get; private set; } = Guid.NewGuid();

	/// <summary>
	/// Final mixed output buffer containing audio from all listeners.
	/// </summary>
	MultiChannelBuffer _outputBuffer;

	/// <summary>
	/// Per-listener audio buffers mixed into the final output buffer.
	/// </summary>
	readonly Dictionary<Listener, MultiChannelBuffer> _outputBuffers = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// Tracks which listener buffers were written to during this mix frame.
	/// </summary>
	readonly HashSet<Listener> _usedListeners = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// Snapshot for the current mix frame, set by StartMixing, read by MixVoices/FinishMixing.
	/// </summary>
	VoiceFrameSnapshot _snapshot;

	/// <summary>
	/// The current voice count for this mixer this frame.
	/// </summary>
	int _voiceCount;

	/// <summary>
	/// Final mixed output buffer containing audio from all listeners.
	/// </summary>
	internal MultiChannelBuffer Output => _outputBuffer;

	float _volume = 1.0f;
	int _maxVoices = 64;

	/// <summary>
	/// The display name for this mixer
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// Scale the volume of our output by this amount
	/// </summary>
	[Range( 0, 1 )]
	public float Volume
	{
		get => Volatile.Read( ref _volume );
		set => Interlocked.Exchange( ref _volume, value.Clamp( 0, 1 ) );
	}

	/// <summary>
	/// The maximum amount of voices to play at one time on this mixer
	/// </summary>
	public int MaxVoices
	{
		get => Volatile.Read( ref _maxVoices );
		set => Interlocked.Exchange( ref _maxVoices, value );
	}

	/// <summary>
	/// If true then this mixer will use custom occlusion tags. If false we'll use what our parent uses.
	/// </summary>
	[Obsolete( "Use OverrideOcclusion + BlockingTags / IgnoredTags instead." )]
	[ToggleGroup( "OverrideOcclusion" ), Hide]
	public bool OverrideOcclusion { get; set; }

	/// <summary>
	/// The tags which occlude our physics.
	/// </summary>
	[Obsolete( "Use BlockingTags instead." )]
	[ToggleGroup( "OverrideOcclusion" ), Hide]
	public TagSet OcclusionTags { get; private set; } = new TagSet();

	/// <summary>
	/// Get an array of occlusion tags our sounds want to hit. May return null if there are none defined!
	/// </summary>
	[Obsolete( "Use GetBlockingTags() instead." )]
	public IReadOnlySet<uint> GetOcclusionTags()
	{
#pragma warning disable CS0618
		if ( !OverrideOcclusion )
		{
			return Parent?.GetOcclusionTags();
		}

		return OcclusionTags?.GetTokens();
#pragma warning restore CS0618
	}

	/// <summary>
	/// If non-empty, audio simulation traces (occlusion, transmission, reverb rays) only register hits on
	/// bodies with one of these tags. Empty = hit everything that isn't in <see cref="IgnoredTags"/>.
	/// </summary>
	[Group( "Simulation" )]
	public TagSet BlockingTags { get; private set; } = new TagSet();

	/// <summary>
	/// Audio simulation traces always skip bodies with these tags (e.g. triggers, sky, passaudio).
	/// Applied on top of <see cref="BlockingTags"/>.
	/// </summary>
	[Group( "Simulation" )]
	public TagSet IgnoredTags { get; private set; } = new TagSet();

	/// <summary>
	/// Walks the parent chain. If either local tag set is non-empty, returns this mixer's <see cref="BlockingTags"/>;
	/// otherwise inherits from parent. Resolved together with <see cref="GetIgnoredTags"/> to avoid split-brain.
	/// </summary>
	public TagSet GetBlockingTags()
	{
		if ( !BlockingTags.IsEmpty || !IgnoredTags.IsEmpty ) return BlockingTags;
		return Parent?.GetBlockingTags();
	}

	/// <summary>
	/// Walks the parent chain. See <see cref="GetBlockingTags"/> for inheritance rules.
	/// </summary>
	public TagSet GetIgnoredTags()
	{
		if ( !BlockingTags.IsEmpty || !IgnoredTags.IsEmpty ) return IgnoredTags;
		return Parent?.GetIgnoredTags();
	}


	float _spatializing = 1.0f;

	/// <summary>
	/// When 0 the sound will come out of all speakers, when 1 it will be fully spatialized
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float Spatializing
	{
		get => Volatile.Read( ref _spatializing );
		set => Interlocked.Exchange( ref _spatializing, value );
	}

	/// <summary>
	/// Legacy misspelled alias for <see cref="Spatializing"/>.
	/// </summary>
	[Obsolete( "Use Spatializing instead." ), Hide]
	public float Spacializing
	{
		get => Spatializing;
		set => Spatializing = value;
	}

	float _distanceAttenuation = 1.0f;

	/// <summary>
	/// Sounds get quieter as they go further away
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float DistanceAttenuation
	{
		get => Volatile.Read( ref _distanceAttenuation );
		set => Interlocked.Exchange( ref _distanceAttenuation, value );
	}


	float _occlusion = 1.0f;

	/// <summary>
	/// How much these sounds can get occluded (0 = no occlusion simulation, 1 = full).
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float Occlusion
	{
		get => Volatile.Read( ref _occlusion );
		set => Interlocked.Exchange( ref _occlusion, value );
	}

	float _reverb = 1.0f;

	/// <summary>
	/// How much reverb is applied to sounds routed through this mixer (0 = dry / disabled, 1 = full).
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float Reverb
	{
		get => Volatile.Read( ref _reverb );
		set => Interlocked.Exchange( ref _reverb, value );
	}

	float _airAborb = 1.0f;

	/// <summary>
	/// How much the air absorbs energy from the sound
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float AirAbsorption
	{
		get => Volatile.Read( ref _airAborb );
		set => Interlocked.Exchange( ref _airAborb, value );
	}

	float _doppler = 1.0f;

	/// <summary>
	/// How much sounds shift in pitch as they and the listener move toward or away from each other (0 = off, 1 = physical).
	/// </summary>
	[Range( 0, 1 ), Group( "Simulation" )]
	public float Doppler
	{
		get => Volatile.Read( ref _doppler );
		set => Interlocked.Exchange( ref _doppler, value );
	}

	/// <summary>
	/// Should this be the only mixer that is heard?
	/// </summary>
	public bool Solo { get; set; }

	/// <summary>
	/// Is this mixer muted?
	/// </summary>
	public bool Mute { get; set; }

	/// <summary>
	/// The default mixer gets all sounds that don't have a mixer specifically assigned
	/// </summary>
	[Hide]
	public bool IsMaster => Parent is null;


	[Hide]
	Mixer Parent { get; set; }

	internal Mixer( Mixer parent )
	{
		// TODO - recreate on speaker config change
		_outputBuffer = new( AudioEngine.ChannelCount );
		Parent = parent;
	}

	/// <summary>
	/// Called at the start of the mixing frame. Stores the snapshot and clears per-frame state.
	/// </summary>
	internal void StartMixing( VoiceFrameSnapshot snapshot )
	{
		_snapshot = snapshot;
		_voiceCount = 0;
		_usedListeners.Clear();
		_outputBuffer.Silence();

		// Dispose per-listener buffers for listeners that were removed this frame.
		foreach ( var removed in snapshot.RemovedListeners )
		{
			if ( _outputBuffers.Remove( removed, out var buf ) ) buf.Dispose();
		}

		StartReverbs( snapshot );
	}

	/// <summary>
	/// Get the buffer for this listener, silencing it on first use each frame.
	/// </summary>
	MultiChannelBuffer GetListenerBuffer( Listener listener )
	{
		if ( !_outputBuffers.TryGetValue( listener, out var buffer ) )
			buffer = _outputBuffers[listener] = new MultiChannelBuffer( AudioEngine.ChannelCount );

		if ( _usedListeners.Add( listener ) ) buffer.Silence();

		return buffer;
	}

	/// <summary>
	/// Recursively mix all child mixers.
	/// </summary>
	internal void MixChildren( VoiceFrameSnapshot snapshot )
	{
		lock ( Lock )
		{
			if ( Children is null || Children.Count == 0 )
				return;

			foreach ( var child in Children )
			{
				child.StartMixing( snapshot );
				child.MixChildren( snapshot );

				if ( child.ShouldMixVoices() )
					child.MixVoices( snapshot );

				child.FinishMixing();

				// Keep the listener split so our processors run over child audio too.
				foreach ( var listener in child._usedListeners )
				{
					if ( !child._outputBuffers.TryGetValue( listener, out var childBuffer ) ) continue;

					GetListenerBuffer( listener ).MixFrom( childBuffer, 1.0f );
				}
			}
		}
	}

	bool ShouldPlay( in VoiceState vs )
	{
		if ( vs.Sampler is null ) return false;
		if ( vs.SourceCount == 0 ) return false;

		// vs.TargetMixer == null means "use the default mixer"
		if ( vs.TargetMixer is null ) return Mixer.Default == this;
		if ( string.IsNullOrEmpty( Name ) ) return false;
		return vs.TargetMixer.Name == Name;
	}

	/// <summary>
	/// Mix snapshot voices that target this mixer.
	/// No locks needed, all data comes from the immutable snapshot.
	/// </summary>
	internal void MixVoices( VoiceFrameSnapshot snapshot )
	{
		// The snapshot already gave out the voices: past the limit only voices fading out are mixed.
		var voices = CollectionsMarshal.AsSpan( snapshot.Voices );
		for ( var i = 0; i < voices.Length; i++ )
		{
			if ( !ShouldPlay( in voices[i] ) ) continue;

			MixVoice( snapshot, voices, i );
			if ( !voices[i].LosingVoice ) _voiceCount++;
		}
	}

	private bool ShouldMixVoices()
	{
		if ( IsMuted() ) return false;
		if ( AnySolo( Master ) ) return IsSolo();

		return true;
	}

	internal bool IsMuted()
	{
		if ( Mute ) return true;
		if ( Parent is null ) return false;

		return Parent.IsMuted();
	}

	internal bool IsSolo()
	{
		if ( Solo ) return true;
		if ( Parent is null ) return false;

		return Parent.IsSolo();
	}

	internal static bool AnySolo( Mixer mixer )
	{
		if ( mixer.Solo ) return true;

		lock ( mixer.Lock )
		{
			if ( mixer.Children is null ) return false;
			foreach ( var child in mixer.Children )
			{
				if ( AnySolo( child ) ) return true;
			}
			return false;
		}
	}

	/// <summary>
	/// Mixing is finished. Apply processors, scale by volume, update meter.
	/// </summary>
	internal void FinishMixing()
	{
		// A muted mixer, or one another's solo silenced, goes quiet at once, tails included
		if ( ShouldMixVoices() ) MixReverbs();
		else StopReverbs();

		ApplyProcessors();

		var volume = Volume;

		if ( !Application.IsEditor )
		{
			if ( string.Equals( Name, "music", StringComparison.OrdinalIgnoreCase ) )
				volume *= Preferences.MusicVolume;
			else if ( string.Equals( Name, "game", StringComparison.OrdinalIgnoreCase ) )
				volume *= Preferences.GameVolume;
			else if ( string.Equals( Name, "voice", StringComparison.OrdinalIgnoreCase ) )
				volume *= Preferences.VoipVolume;
		}

		// Scale per listener, not the collapsed output: our parent reads these buffers directly.
		foreach ( var listener in _usedListeners )
		{
			if ( !_outputBuffers.TryGetValue( listener, out var targetBuffer ) ) continue;

			targetBuffer.Scale( volume );
			_outputBuffer.MixFrom( targetBuffer, 1.0f );
		}

		Meter.Add( _outputBuffer, _voiceCount );
	}

	static readonly ProfileScope _mixVoice = new( "Audio.MixVoice" );
	MultiChannelBuffer mixBuffer = new( AudioEngine.ChannelCount );
	readonly MultiChannelBuffer[] _directBuffers = new MultiChannelBuffer[AudioEngine.ChannelCount + 1];
	readonly MultiChannelBuffer _reverbMonoBuffer = new( 1 );
	readonly MultiChannelBuffer _reverbFilteredBuffer = new( 1 );

	/// <summary>
	/// Mix one voice described by the snapshot. No locks, all inputs come from the snapshot,
	/// outputs go to snapshot.Voices[voiceIndex].Output* fields.
	/// </summary>
	void MixVoice( VoiceFrameSnapshot snapshot, Span<VoiceState> voices, int voiceIndex )
	{
		using var _ = _mixVoice.Start();

		if ( (uint)voiceIndex >= (uint)voices.Length ) return;
		ref readonly var vs = ref voices[voiceIndex];

		var volume = vs.Volume * vs.FadeVolume;

		if ( vs.IsFadingIn && vs.FadeInTimer ) voices[voiceIndex].OutputFadeInComplete = true;

		var samples = vs.Sampler.GetLastReadSamples();
		var buffer = samples.Get( AudioChannel.Left );

		voices[voiceIndex].OutputAmplitude = buffer.LevelMax;

		if ( vs.HasLipSync ) vs.LipSync.ProcessLipSync( buffer );
		if ( vs.Loopback && !AudioEngine.VoiceLoopback ) return;

		voices[voiceIndex].OutputMixed = true;

		// A voice taken away or given back, or at the end of its fade out, fades over this buffer instead of cutting mid-wave.
		// Faded out, it's mixed once more on silence to play out the effects' tails before it can be dropped.
		var handle = vs.Handle;
		var to = vs.LosingVoice || vs.FadedOut ? 0f : 1f;
		var from = handle.Started ? handle.VoiceGain : to;
		handle.Started = true;
		var flush = from == 0f && to == 0f;
		if ( flush )
		{
			if ( handle.Silent ) return;
			samples.Silence();
			handle.Silent = true;
		}
		else
		{
			if ( from != to ) samples.Ramp( from, to );
			handle.VoiceGain = to;
			handle.Silent = false;
		}

		var allModels = CollectionsMarshal.AsSpan( snapshot.AllModels );
		var allBinaurals = CollectionsMarshal.AsSpan( snapshot.AllBinaurals );
		var allParams = CollectionsMarshal.AsSpan( snapshot.AllParams );

		for ( var i = 0; i < vs.SourceCount; i++ )
		{
			DirectSoundModel source;
			Listener listener;
			Transform mixTransform;

			if ( vs.ListenLocal )
			{
				source = allModels[vs.SourceOffset];
				listener = Listener.Local;
				mixTransform = default;
			}
			else
			{
				var listeners = CollectionsMarshal.AsSpan( snapshot.Listeners );
				ref readonly var ls = ref listeners[i];
				if ( ls.Scene != vs.Scene ) continue;
				source = allModels[vs.SourceOffset + i];
				listener = ls.Listener;
				mixTransform = ls.MixTransform;
			}

			if ( source is null ) continue;

			var sourceParams = allParams[vs.SourceOffset + i];

			float mixerReverbScale = Reverb;
			if ( vs.HasReverb && mixerReverbScale > 0f )
			{
				var reverbSendLevel = sourceParams.ReverbAmount * mixerReverbScale * ReverbLevel( listener, in sourceParams, vs.ReverbRoom ) * volume;

				// The send is filtered by the occlusion per band, the gate guesses with the mid band.
				if ( reverbSendLevel * vs.ReverbRoom.Mix * (sourceParams.OcclusionEnabled ? sourceParams.TransmissionBands.Mid : 1f) >= ReverbAudible )
				{
					// From the dry samples, the send level carries the sound's falloff.
					FillReverbSend( samples, reverbSendLevel, source, in sourceParams );
					GetReverb( listener, in vs.ReverbRoom )?.Feed( _reverbFilteredBuffer, vs.ReverbRoom.Mix );
				}
			}

			// The flush has no input, but the effects still carry the last buffer's tail
			if ( source.SkipSilent( listener, volume, Occlusion, in sourceParams ) && !flush ) continue;

			// Mono sources stay mono until the binaural effect makes them stereo.
			var direct = DirectBuffer( samples.ChannelCount );
			source.Apply( listener, samples, direct, Occlusion, volume, in sourceParams );

			if ( !ConvertToBinaural( allBinaurals[vs.SourceOffset + i], mixTransform, in vs, direct, mixBuffer ) )
				mixBuffer.CopyFromUpmix( direct );

			GetListenerBuffer( listener ).MixFrom( mixBuffer, 1.0f );
		}
	}

	// Below this (-80 dB) a voice's send can't be heard, the same floor the direct sound uses.
	const float ReverbAudible = 1e-4f;

	MultiChannelBuffer DirectBuffer( int channels )
	{
		channels = Math.Clamp( channels, 1, _directBuffers.Length - 1 );
		return _directBuffers[channels] ??= new MultiChannelBuffer( channels );
	}

	// Reverb against the direct sound at the room's critical distance, where physically they match. -14 dB.
	const float ReverbTrim = 0.2f;

	/// <summary>
	/// Reverb send of a source in its room, the reverb unit has unity gain. It follows the sound's own falloff, so how wet a sound
	/// is depends on the room and the distance and not on the range it was given. Against the direct sound it is
	/// <see cref="ReverbTrim"/> at the room's critical distance and grows with the square root of the distance, half the slope
	/// of a diffuse field in dB, never past the direct sound.
	/// </summary>
	static float ReverbLevel( Listener listener, in DirectSoundParams p, in ReverbSnapshot room )
	{
		if ( !p.DistanceAttenuation ) return ReverbTrim;

		var dist = p.Position.Distance( listener.MixTransform.Position );
		// A curve that doesn't end at zero still stops at the sound's distance.
		if ( p.FalloffMode == SoundFalloffMode.Curve && dist >= p.Distance ) return 0f;

		float direct = SoundFalloff.Gain( p.FalloffMode, p.Falloff, p.MinDistance, p.Distance, dist );
		// A diffuse field would grow with distance over critical distance against the direct sound, the square root halves that in dB.
		float critical = MathF.Max( room.CriticalDistanceMeters * 39.37f, 1f );
		float ratio = MathF.Min( 1f, ReverbTrim * MathF.Sqrt( dist / critical ) );
		// Barron's revised theory: the reflected field's amplitude falls by exp(-0.02 r / T60), r in meters.
		float falloff = MathF.Exp( -0.02f * dist / 39.37f / MathF.Max( room.DecayTime, 0.05f ) );
		return direct * ratio * falloff;
	}

	/// <summary>
	/// Mono mix of the dry voice into <see cref="_reverbFilteredBuffer"/>, filtered by the voice's occlusion: the send to its
	/// room's reverb.
	/// </summary>
	void FillReverbSend( MultiChannelBuffer dry, float scale, DirectSoundModel model, in DirectSoundParams p )
	{
		var weight = 1f / dry.ChannelCount;
		var mono = _reverbMonoBuffer.Get( 0 );
		mono.Silence();
		for ( var inCh = 0; inCh < dry.ChannelCount; inCh++ )
			mono.MixFrom( dry.Get( inCh ), weight );

		model.FilterReverbSend( _reverbMonoBuffer, _reverbFilteredBuffer, scale, Occlusion, in p );
	}

	/// <summary>
	/// Spatialize the voice based on its snapshotted position and spatialization parameters. False when it isn't
	/// spatialized and <paramref name="output"/> wasn't written.
	/// </summary>
	bool ConvertToBinaural( BinauralEffect binaural, Transform mixTransform, in VoiceState vs, MultiChannelBuffer input, MultiChannelBuffer output )
	{
		if ( binaural is null ) return false;

		if ( vs.ListenLocal )
		{
			var localSpatial = 0.1f * Spatializing;
			// ListenLocal voices on mixers with Spatializing==0 (music/UI default) would just
			// run a near-identity HRIR convolution; inputoutput already holds the desired output.
			if ( localSpatial <= 0f ) return false;

			var pos = vs.Position;
			while ( pos.Length < 0.5f ) pos += new Vector3( 1, 0, 0 );

			binaural.Apply( pos, localSpatial, useNearestInterpolation: true, input, output );
			return true;
		}

		var soundDirectionLocal = mixTransform.PointToLocal( vs.Position );
		var spacial = vs.SpacialBlend * Spatializing;

		var soundDistance = soundDirectionLocal.Length;
		if ( soundDistance < 32.0f )
		{
			spacial *= soundDistance.Remap( 1.0f, 32.0f, 0, 1.0f );
			soundDirectionLocal = soundDistance <= 0.1f
				? new Vector3( 0.1f, 0, 0 )
				: soundDirectionLocal.Normal * soundDistance;
		}

		// Bilinear costs no more than nearest and switching between them changes the timbre.
		bool useNearest = vs.IsVoice || vs.Loopback;
		binaural.Apply( soundDirectionLocal, spacial, useNearest, input, output );
		return true;
	}

	/// <summary>
	/// Stop all sound handles using this mixer
	/// </summary>
	public void StopAll( float fade )
	{
		SoundHandle.StopAll( fade, this );
	}
}



