using NativeEngine;
using System.Collections.Concurrent;

namespace Sandbox;

/// <summary>
/// One OVR lipsync analysis. It has to follow a single stream of audio, it keeps a history of what it heard.
/// Created and released on the main thread, processed and destroyed on the mix thread.
/// </summary>
internal sealed class LipSyncContext
{
	/// <summary>
	/// Released contexts, destroyed at the start of the next mix so none goes while <see cref="Process"/> uses it.
	/// </summary>
	static readonly ConcurrentQueue<uint> _destructionQueue = new();

	/// <summary>
	/// Released contexts reset for the next (<see cref="MaxSpares"/> at most): making one takes 7-8 ms on the main thread (the
	/// enhanced provider's model), and a game that lip syncs every chat message read aloud makes one for each.
	/// </summary>
	static readonly ConcurrentQueue<uint> _spares = new();

	const int MaxSpares = 8;

	/// <summary>Released contexts waiting to be used again. For tests.</summary>
	internal static int SpareCount => _spares.Count;

	readonly uint _handle;

	// Volatile so the mix thread stops using it without a lock
	volatile bool _released;

	/// <summary>
	/// The viseme weights, written by the mix thread.
	/// </summary>
	public float[] Visemes { get; } = new float[(int)OVRLipSync.Viseme.Count];

	public IReadOnlyList<float> VisemesReadOnly { get; }

	public int FrameNumber { get; private set; }
	public int FrameDelay { get; private set; }
	public float LaughterScore { get; private set; }

	public LipSyncContext()
	{
		if ( !_spares.TryDequeue( out _handle ) )
		{
			OVRLipSyncGlobal.ovrLipSync_CreateContextEx(
				out _handle,
				OVRLipSync.ContextProvider.Enhanced_with_Laughter,
				VoiceManager.SampleRate,
				true );
		}

		VisemesReadOnly = Array.AsReadOnly( Visemes );
	}

	/// <summary>
	/// Stop analysing and, at the start of the next mix, reset it for the next context or destroy it. Anything still holding
	/// it reads the last weights.
	/// </summary>
	public void Release()
	{
		if ( _released ) return;

		_released = true;
		_destructionQueue.Enqueue( _handle );
	}

	/// <summary>
	/// Called by the mixing thread at the start of each mix, so no context is destroyed while it's being processed.
	/// </summary>
	internal static void DrainDestructionQueue()
	{
		while ( _destructionQueue.TryDequeue( out var handle ) )
		{
			if ( _spares.Count < MaxSpares && OVRLipSyncGlobal.ovrLipSync_ResetContext( handle ) == OVRLipSync.Result.Success )
				_spares.Enqueue( handle );
			else
				OVRLipSyncGlobal.ovrLipSync_DestroyContext( handle );
		}
	}

	/// <summary>
	/// Analyse the next buffer of audio. Mix thread only.
	/// </summary>
	internal unsafe void Process( Audio.MixBuffer buffer )
	{
		if ( _released ) return;
		if ( buffer is null || buffer._native.IsNull ) return;

		var pData = buffer._native.GetDataPointer();
		if ( pData == IntPtr.Zero ) return;

		fixed ( float* pVisemes = Visemes )
		{
			var frame = new OVRLipSync.Frame
			{
				Visemes = (IntPtr)pVisemes,
				VisemesLength = (uint)Visemes.Length,
			};

			var r = OVRLipSyncGlobal.ovrLipSync_ProcessFrameEx(
				_handle,
				pData,
				Audio.AudioEngine.MixBufferSize,
				OVRLipSync.AudioDataType.F32_Mono,
				ref frame );

			if ( r == OVRLipSync.Result.Success )
			{
				FrameNumber = frame.FrameNumber;
				FrameDelay = frame.FrameDelay;
				LaughterScore = frame.LaughterScore;
			}
			else
			{
				Log.Warning( r );
			}
		}
	}
}
