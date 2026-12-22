using Sandbox.Utility;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox.Audio;

/// <summary>
/// Bridges the native audio callback and the managed mixing graph.
/// Main thread calls UpdateGlobals, ApplyWritebacks, QueueSamplerDisposal, QueueAcousticModelDisposal.
/// The native feeder thread calls MixOneBuffer to stay ahead of the device, the device callback when it falls behind.
/// </summary>
static class MixingThread
{
	static readonly ProfileScope _sampleVoices = new( "Audio.SampleVoices" );
	static readonly ProfileScope _mixVoices = new( "Audio.Mix" );
	static readonly ProfileScope _finishVoices = new( "Audio.FinishVoices" );

	// PackageLoader acquires this during hotload to pause mixing.
	static readonly Lock _lockObject = new Lock();
	internal static Lock LockObject => _lockObject;

	// Triple-buffer rotation: main writes → ready hand-off → mix reads.
	// The ready slot and its publication bit move together in one exchange.
	const int FreshSnapshot = 1 << 2;
	static readonly VoiceFrameSnapshot[] _snapshots = [new(), new(), new()];

	static int _writableSlot = 2;
	static int _readySlot = 1;
	static int _activeMixSlot;

	// _completedSnapshot: decoupled from the rotation so writebacks survive when mix outruns main.
	static VoiceFrameSnapshot _completedSnapshot = _snapshots[0];

	// Disposals are staged on the main thread then flushed after the new snapshot is published,
	// ensuring the mix thread never encounters a disposed object mid-mix.
	static readonly ConcurrentQueue<AudioSampler> _samplerDisposalQueue = new();
	static readonly ConcurrentQueue<DirectSoundModel> _acousticModelDisposalQueue = new();
	static readonly ConcurrentQueue<BinauralEffect> _binauralDisposalQueue = new();
	static readonly ConcurrentQueue<AudioProcessor> _processorRemovalQueue = new();
	static readonly List<AudioSampler> _pendingSamplerDisposals = new();
	static readonly List<DirectSoundModel> _pendingAcousticModelDisposals = new();
	static readonly List<BinauralEffect> _pendingBinauralDisposals = new();

	static readonly List<SoundHandle> _buildVoiceList = new();
	static readonly Dictionary<Mixer, int> _voicesPerMixer = new( ReferenceEqualityComparer.Instance );

	/// <summary>Main thread: sequence of the last snapshot built.</summary>
	internal static long LastSnapshot { get; private set; }

	/// <summary>Sequence of the last snapshot the mix thread finished.</summary>
	static long _mixedSnapshot;

	static void FlushPendingDisposals()
	{
		foreach ( var s in _pendingSamplerDisposals ) _samplerDisposalQueue.Enqueue( s );
		foreach ( var s in _pendingAcousticModelDisposals ) _acousticModelDisposalQueue.Enqueue( s );
		foreach ( var b in _pendingBinauralDisposals ) _binauralDisposalQueue.Enqueue( b );
		_pendingSamplerDisposals.Clear();
		_pendingAcousticModelDisposals.Clear();
		_pendingBinauralDisposals.Clear();
	}

	internal static void DrainDisposals()
	{
		FlushPendingDisposals();

		lock ( _lockObject )
		{
			foreach ( var snapshot in _snapshots ) snapshot.Reset();
			_buildVoiceList.Clear();
			_writableSlot = 2;
			_readySlot = 1;
			_activeMixSlot = 0;

			DrainQueues();
		}
	}

	/// <summary>
	/// Dispose what waited for the mix to be done with it: stopped voices' samplers, acoustic models and binaural effects,
	/// removed processors, lip sync contexts. After a mix, or with the mix lock held.
	/// </summary>
	static void DrainQueues()
	{
		while ( _samplerDisposalQueue.TryDequeue( out var s ) ) s.Dispose();
		while ( _acousticModelDisposalQueue.TryDequeue( out var s ) ) s.Dispose();
		while ( _binauralDisposalQueue.TryDequeue( out var b ) ) b.Dispose();
		DrainProcessorRemovals();
		LipSyncContext.DrainDestructionQueue();
	}

	/// <summary>Mixes done, counted by the mixing thread; the main thread reads it to see whether the device is mixing.</summary>
	static int _mixes;
	static int _mixesSeen;
	static long _mixesSeenAt;

	/// <summary>Main thread: nothing mixed for <see cref="IdleSeconds"/>, so no voice is heard and none needs fading out.</summary>
	static bool _notMixing;

	/// <summary>
	/// Seconds without a mix before the main thread disposes what waits for the mix. With no output device (a machine
	/// without one, a container) <see cref="MixOneBuffer"/> never runs, so those queues never emptied: a closed game's
	/// removed processors held its whole assembly context, its scene and its GPU resources, and every stopped voice's
	/// native audio objects stayed.
	/// </summary>
	internal const double IdleSeconds = 1;

	/// <summary>
	/// Main thread, each frame: if nothing has mixed for <see cref="IdleSeconds"/> up to <paramref name="now"/> (a
	/// <see cref="System.Diagnostics.Stopwatch"/> timestamp), empty the disposal queues.
	/// </summary>
	internal static void DrainWhenNotMixing( long now )
	{
		var mixes = Volatile.Read( ref _mixes );
		if ( mixes != _mixesSeen || _mixesSeenAt == 0 )
		{
			_mixesSeen = mixes;
			_mixesSeenAt = now;
			_notMixing = false;
			return;
		}

		if ( now - _mixesSeenAt < IdleSeconds * System.Diagnostics.Stopwatch.Frequency ) return;
		_notMixing = true;
		if ( _samplerDisposalQueue.IsEmpty && _acousticModelDisposalQueue.IsEmpty && _binauralDisposalQueue.IsEmpty && _processorRemovalQueue.IsEmpty ) return;

		// The lock keeps a mix that starts meanwhile from using what's disposed here
		if ( !_lockObject.TryEnter() ) return;
		try
		{
			DrainQueues();
		}
		finally
		{
			_lockObject.Exit();
		}
	}

	internal static void QueueProcessorRemoval( AudioProcessor processor )
	{
		if ( processor is not null ) _processorRemovalQueue.Enqueue( processor );
	}

	static void DrainProcessorRemovals()
	{
		while ( _processorRemovalQueue.TryDequeue( out var processor ) )
		{
			try
			{
				processor.OnRemovedInternal();
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Exception removing processor: {processor} - {e.Message}" );
			}
		}
	}

	internal static void QueueSamplerDisposal( AudioSampler sampler )
	{
		if ( sampler is not null ) _pendingSamplerDisposals.Add( sampler );
	}

	internal static void QueueAcousticModelDisposal( DirectSoundModel source )
	{
		if ( source is not null ) _pendingAcousticModelDisposals.Add( source );
	}

	internal static void QueueBinauralDisposal( BinauralEffect binaural )
	{
		if ( binaural is not null ) _pendingBinauralDisposals.Add( binaural );
	}

	internal static void ApplyWritebacks()
	{
		var snapshot = Volatile.Read( ref _completedSnapshot );
		var writebackCount = snapshot.WritebacksReady;
		if ( writebackCount == 0 ) return;

		var voices = CollectionsMarshal.AsSpan( snapshot.Voices );
		for ( var i = 0; i < writebackCount; i++ )
		{
			ref readonly var vs = ref voices[i];
			var handle = vs.Handle;
			if ( !handle.IsValid() ) continue;

			handle.Amplitude = vs.OutputAmplitude;
			if ( vs.OutputFadeInComplete ) handle.IsFadingIn = false;
			if ( vs.OutputFinished ) handle.Finished = true;
		}
	}

	/// <summary>Apply writebacks, build a fresh snapshot, publish, flush disposals.</summary>
	internal static void UpdateGlobals()
	{
		ApplyWritebacks();
		BuildSnapshot( _snapshots[_writableSlot] );
		_writableSlot = Interlocked.Exchange( ref _readySlot, _writableSlot | FreshSnapshot ) & ~FreshSnapshot;

		FlushPendingDisposals();
		DrainWhenNotMixing( System.Diagnostics.Stopwatch.GetTimestamp() );
	}

	static void BuildSnapshot( VoiceFrameSnapshot snapshot )
	{
		snapshot.Reset();

		Sandbox.SoundSimulationSystem.BeginPrimeFrame();

		foreach ( var listener in Listener.ActiveList )
		{
			if ( listener.Scene?.IsSuspended == true ) continue;

			listener.MixTransform = listener.Transform;
			listener.Motion.Update( listener.MixTransform.Position, RealTime.NowDouble );
			snapshot.Listeners.Add( new ListenerState
			{
				Listener = listener,
				MixTransform = listener.MixTransform,
				Scene = listener.Scene
			} );
		}

		snapshot.RemovedListeners.AddRange( Listener.RemovedList );
		Listener.RemovedList.Clear();

		// Snapshot the active set (PreTick may Dispose, which mutates it), then compact in place.
		_buildVoiceList.Clear();
		SoundHandle.CopyActiveUnfiltered( _buildVoiceList );

		var write = 0;
		var span = CollectionsMarshal.AsSpan( _buildVoiceList );
		for ( var i = 0; i < span.Length; i++ )
		{
			var handle = span[i];
			if ( !handle.PreTick() ) continue;
			span[write++] = handle;
		}
		CollectionsMarshal.SetCount( _buildVoiceList, write );

		var sequence = snapshot.Sequence = ++LastSnapshot;
		foreach ( var handle in _buildVoiceList )
		{
			handle.UpdateVoicePriority( snapshot.Listeners, sequence );
		}

		// Loudest first, newest first between equals: a total order, so the same sounds always get the same voices.
		_buildVoiceList.Sort( static ( a, b ) =>
		{
			var c = b.VoicePriority.CompareTo( a.VoicePriority );
			return c != 0 ? c : b._createdIndex.CompareTo( a._createdIndex );
		} );

		CollectionsMarshal.SetCount( snapshot.Voices, write );
		var voices = CollectionsMarshal.AsSpan( snapshot.Voices );
		var mixed = Volatile.Read( ref _mixedSnapshot );

		_voicesPerMixer.Clear();
		for ( var i = 0; i < write; i++ )
		{
			var handle = _buildVoiceList[i];
			var mixer = handle.GetEffectiveMixer();

			// An unheard sound gets no voice: it loses one it held like any other, faded out, and plays on unmixed
			var ranked = mixer is not null && !handle.Unheard;
			var rank = ranked ? _voicesPerMixer.GetValueOrDefault( mixer ) : int.MaxValue;
			if ( ranked ) _voicesPerMixer[mixer] = rank + 1;

			if ( mixer is not null && rank < mixer.MaxVoices )
			{
				handle.VoiceSnapshot = sequence;
				handle.TickForSnapshot( snapshot.RemovedListeners );
				voices[i] = handle.BuildVoiceState( snapshot, false );
			}
			// Held a voice in a snapshot that may be mixed after the last one done, or hasn't played out its tail: fade it out
			// instead of cutting it off.
			else if ( mixer is not null && !_notMixing && handle.VoiceSnapshot != 0 && (handle.VoiceSnapshot >= mixed || !handle.Silent) )
			{
				handle.TickForSnapshot( snapshot.RemovedListeners );
				voices[i] = handle.BuildVoiceState( snapshot, true );
			}
			else
			{
				voices[i] = handle.BuildSampleOnlyVoiceState();
			}
		}

		snapshot.MasterVolume = Sound.MasterVolume;
	}

	static volatile float _avgMixTimeMs;
	/// <summary>Exponentially weighted average mix buffer time in milliseconds. Safe to read from any thread.</summary>
	internal static float AverageMixTimeMs => _avgMixTimeMs;

	internal static void MixOneBuffer()
	{
		var startTs = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			lock ( _lockObject )
			{
				if ( _captured )
				{
					_silence.SendToOutput();
					return;
				}

				Mix( LatestSnapshot() );
				_mixOutput.SendToOutput();
			}
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Sound Mixer Exception: {e.Message}" );
		}

		// Update EWMA mix timing.
		var elapsedMs = (float)(System.Diagnostics.Stopwatch.GetElapsedTime( startTs ).TotalMilliseconds);
		_avgMixTimeMs = _avgMixTimeMs * 0.95f + elapsedMs * 0.05f;

		// Drain disposal queues after mixing so objects are valid for the duration of the mix.
		DrainQueues();
		Volatile.Write( ref _mixes, _mixes + 1 );
	}

	static bool _captured;
	static readonly MultiChannelBuffer _silence = new( AudioEngine.ChannelCount );

	/// <summary>
	/// While a video writer records the game's sound through <see cref="MixTo"/>, the device is sent silence instead of
	/// mixing, so every buffer of sound goes to the recording.
	/// </summary>
	internal static void SetCaptured( bool captured )
	{
		lock ( _lockObject )
		{
			_silence.Silence();
			_captured = captured;
		}
	}

	/// <summary>
	/// Mix the next buffer to <paramref name="output"/> instead of the device, for a video writer recording the game
	/// audio with <see cref="SetCaptured"/> on.
	/// </summary>
	internal static void MixTo( Action<CAudioMixDeviceBuffers> output )
	{
		lock ( _lockObject )
		{
			Mix( LatestSnapshot() );
			output( _mixOutput._native );
		}

		DrainQueues();
		Volatile.Write( ref _mixes, _mixes + 1 );
	}

	/// <summary>The snapshot to mix: main's newest if it published one, else the current one again. Under the lock.</summary>
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining )]
	static VoiceFrameSnapshot LatestSnapshot()
	{
		if ( (Volatile.Read( ref _readySlot ) & FreshSnapshot) != 0 )
			_activeMixSlot = Interlocked.Exchange( ref _readySlot, _activeMixSlot ) & ~FreshSnapshot;

		return _snapshots[_activeMixSlot];
	}

	static readonly MultiChannelBuffer _mixOutput = new( AudioEngine.ChannelCount );
	static readonly MasterLimiter _limiter = new();

	static void Mix( VoiceFrameSnapshot snapshot )
	{
		SampleVoices( snapshot );

		using ( _mixVoices.Start() )
		{
			Mixer.Master.StartMixing( snapshot );
			Mixer.Master.MixChildren( snapshot );
			Mixer.Master.MixVoices( snapshot );
			Mixer.Master.FinishMixing();
		}

		FinishVoices( snapshot );

		_mixOutput.Silence();
		_mixOutput.MixFrom( Mixer.Master.Output, snapshot.MasterVolume );
		_limiter.Process( _mixOutput );
		_mixOutput.HardLimit();
	}

	/// <summary>
	/// Advance each sampler and fill the buffers used by the mix. This runs on the mix thread
	/// so it can keep sampling while game workers are busy.
	/// </summary>
	static void SampleVoices( VoiceFrameSnapshot snapshot )
	{
		using var _ = _sampleVoices.Start();

		foreach ( ref var v in CollectionsMarshal.AsSpan( snapshot.Voices ) )
		{
			if ( v.Sampler is null ) continue;
			v.Handle.SampleWithSeek( v.Sampler, v.Pitch, v.SourceCount != 0 );
			v.FadedOut = v.IsFadingOut && v.FadeOutTimer;
			v.OutputMixed = false;

			if ( v.SourceCount == 0 ) PlayedUnheard( v.Handle );
		}
	}

	/// <summary>Sampled but not heard: when it's heard again it fades in, and there's nothing to fade out.</summary>
	static void PlayedUnheard( SoundHandle handle )
	{
		handle.Started = true;
		handle.VoiceGain = 0f;
		handle.Silent = true;
	}

	static void FinishVoices( VoiceFrameSnapshot snapshot )
	{
		using var _ = _finishVoices.Start();

		var voices = CollectionsMarshal.AsSpan( snapshot.Voices );
		for ( var i = 0; i < voices.Length; i++ )
		{
			ref var v = ref voices[i];
			if ( v.Sampler is null ) continue;

			// No mixer mixed it (muted, soloed out, loopback off): it played on unheard and has no tail to play out.
			if ( v.SourceCount != 0 && !v.OutputMixed ) PlayedUnheard( v.Handle );

			// Reverb tails ring out in the mixer's shared reverbs, the voice is done when its sound is.
			if ( v.Sampler.ShouldContinueMixing && !v.IsFadingOut ) continue;
			if ( v.IsFadingOut ? !v.FadedOut : v.FadeOutTimer == false ) continue;

			// Faded out this buffer, it plays out its effects' tails in the next one.
			if ( v.IsFadingOut && v.OutputMixed && !v.Handle.Silent ) continue;

			v.OutputFinished = true;
		}

		// Volatile write acts as a release barrier so Output* writes are visible to the main thread.
		snapshot.WritebacksReady = snapshot.Voices.Count;
		Volatile.Write( ref _completedSnapshot, snapshot );
		Volatile.Write( ref _mixedSnapshot, snapshot.Sequence );
	}
}

