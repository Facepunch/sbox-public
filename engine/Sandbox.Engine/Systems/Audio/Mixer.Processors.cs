using Sandbox.Utility;
using System.Runtime.InteropServices;

namespace Sandbox.Audio;

public partial class Mixer
{
	// Copy-on-write: main thread replaces the reference; mix thread reads it atomically and iterates a stable snapshot.
	volatile List<AudioProcessor> _processorList = [];

	public void AddProcessor( AudioProcessor ap )
	{
		ThreadSafe.AssertIsMainThread();
		_processorList = [.. _processorList, ap];
	}

	public void ClearProcessors()
	{
		ThreadSafe.AssertIsMainThread();
		var old = _processorList;
		_processorList = [];
		foreach ( var p in old ) MixingThread.QueueProcessorRemoval( p );
	}

	public void RemoveProcessor( AudioProcessor ap )
	{
		ThreadSafe.AssertIsMainThread();
		_processorList = [.. _processorList.Where( p => p != ap )];
		MixingThread.QueueProcessorRemoval( ap );
	}

	[Hide]
	public int ProcessorCount => _processorList.Count;

	public AudioProcessor[] GetProcessors() => _processorList.ToArray();

	public T GetProcessor<T>() where T : AudioProcessor => _processorList.OfType<T>().FirstOrDefault();

	static readonly ProfileScope _processors = new( "Audio.ApplyProcessors" );

	// Instance field: each Mixer has its own processor scratch buffer.
	// Previously static, which was a data race when multiple mixers ran on the mix thread.
	MultiChannelBuffer _processorBuffer;
	readonly Dictionary<Listener, int> _processorSilentSamples = new( ReferenceEqualityComparer.Instance );

	// A quiet buffer can fall between echoes. Require two seconds below -140 dB before
	// retiring a tail, rather than imposing a duration limit on audible reverb.
	const float ProcessorSilenceThreshold = 1e-7f;

	/// <summary>
	/// Apply the processors in place to each per-listener buffer. These include everything our
	/// children mixed in, so a mixer's processors cover its whole subtree.
	/// </summary>
	void ApplyProcessors()
	{
		using var _ = _processors.Start();

		var processors = _processorList;

		if ( _snapshot is not null && _snapshot.RemovedListeners.Count > 0 )
		{
			foreach ( var processor in processors )
				processor.RemoveListeners( _snapshot.RemovedListeners );
			foreach ( var listener in _snapshot.RemovedListeners )
				_processorSilentSamples.Remove( listener );
		}

		if ( processors.Count == 0 )
		{
			_processorSilentSamples.Clear();
			return;
		}

		// Voices and child mixers wake their listeners. Only unfinished tails receive silence.
		foreach ( var listener in _usedListeners )
			_processorSilentSamples[listener] = 0;

		if ( ShouldMixVoices() )
		{
			foreach ( var listener in _processorSilentSamples.Keys )
				GetListenerBuffer( listener );
		}

		foreach ( var listener in _usedListeners )
		{
			if ( !_outputBuffers.TryGetValue( listener, out var targetBuffer ) )
				continue;

			var mixTransform = default( Transform );
			if ( _snapshot is not null )
			{
				var listeners = CollectionsMarshal.AsSpan( _snapshot.Listeners );
				for ( var i = 0; i < listeners.Length; i++ )
				{
					if ( listeners[i].Listener == listener )
					{
						mixTransform = listeners[i].MixTransform;
						break;
					}
				}
			}

			var active = ApplyProcessors( processors, targetBuffer, listener, mixTransform );
			var silentSamples = active ? 0 : _processorSilentSamples[listener] + AudioEngine.MixBufferSize;
			if ( silentSamples < AudioEngine.SamplingRate * 2 )
			{
				_processorSilentSamples[listener] = silentSamples;
				continue;
			}

			_processorSilentSamples.Remove( listener );
			// Discard inaudible state so the next sound starts fresh.
			Listener[] retired = [listener];
			foreach ( var processor in processors )
				processor.RemoveListeners( retired );
		}
	}

	static bool HasProcessorSignal( MultiChannelBuffer buffer )
	{
		for ( int channel = 0; channel < buffer.ChannelCount; channel++ )
		{
			foreach ( var sample in buffer.Get( channel ).Buffer )
				if ( MathF.Abs( sample ) > ProcessorSilenceThreshold ) return true;
		}
		return false;
	}

	bool ApplyProcessors( List<AudioProcessor> processors, MultiChannelBuffer targetBuffer, Listener listener, Transform mixTransform )
	{
		var active = HasProcessorSignal( targetBuffer );
		foreach ( var processor in processors )
		{
			if ( !processor.Enabled ) continue;
			if ( processor.Mix <= 0 ) continue;
			if ( processor.TargetListener is not null && processor.TargetListener != listener ) continue;

			try
			{
				if ( _processorBuffer is not null && _processorBuffer.ChannelCount != targetBuffer.ChannelCount )
				{
					_processorBuffer.Dispose();
					_processorBuffer = null;
				}

				_processorBuffer ??= new MultiChannelBuffer( targetBuffer.ChannelCount );
				_processorBuffer.CopyFrom( targetBuffer );

				processor._listener = mixTransform;
				processor.SetListener( listener );
				processor.ProcessInPlace( _processorBuffer );
				// Check intermediate output too: a later processor can delay or cancel it.
				active |= HasProcessorSignal( _processorBuffer );

				targetBuffer.Scale( (1.0f - processor.Mix).Clamp( 0f, 1f ) );
				targetBuffer.MixFrom( _processorBuffer, processor.Mix.Clamp( 0, 1 ) );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Exception running processor: {processor} - {e.Message}" );
			}
		}
		return active;
	}
}
