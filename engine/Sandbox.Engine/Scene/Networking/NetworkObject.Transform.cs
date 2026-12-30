using Sandbox.Network;

namespace Sandbox;

internal sealed partial class NetworkObject
{
	private const int SnapshotPositionSlot = 1;
	private const int SnapshotRotationSlot = 2;
	private const int SnapshotScaleSlot = 3;
	private const int SnapshotInterpolationSlot = 4;

	bool _clearInterpolationFlag;

	internal void ClearInterpolation()
	{
		ClearStep();

		if ( IsProxy ) return;

		_clearInterpolationFlag = true;
		MarkDirty();
	}

	/// <summary>
	/// Only changes to locally authored, synchronized transform channels need a new snapshot.
	/// Interpolated poses and inherited world transforms are not replicated state.
	/// </summary>
	internal void MarkTransformDirty( in Transform previous, in Transform value )
	{
		if ( !IsProxy && HasSyncedTransformChange( previous, value ) )
			MarkDirty();
	}

	private bool HasSyncedTransformChange( in Transform previous, in Transform value )
	{
		var flags = GameObject.Network.Flags;
		return ((flags & NetworkFlags.NoPositionSync) == 0 && !previous.Position.Equals( value.Position ))
			|| ((flags & NetworkFlags.NoRotationSync) == 0 && !previous.Rotation.Equals( value.Rotation ))
			|| ((flags & NetworkFlags.NoScaleSync) == 0 && !previous.Scale.Equals( value.Scale ));
	}

	// Keep the previous pose for creates and transforms authored by both fixed and frame updates.
	Transform _stepFrom;
	double _stepStart = double.NaN;
	double _stepEnd;
	bool _mixedStep;

	internal void ClearStep()
	{
		_stepStart = double.NaN;
		_stepEnd = 0;
	}

	/// <summary>
	/// Remember the pose before the first write of a fixed step. Frame writes replace
	/// only the channels they edit, so sampling the rest still follows local playback.
	/// </summary>
	internal void OnLocalTransformSet( in Transform from, in Transform to, bool stepped )
	{
		if ( stepped )
		{
			if ( _stepStart != Time.NowDouble )
			{
				_stepFrom = from;
				_stepStart = Time.NowDouble;
				_stepEnd = Time.NowDouble + Time.Delta;
				_mixedStep = false;
			}

			return;
		}

		if ( Time.NowDouble >= _stepEnd )
			return;

		if ( !IsProxy && !_mixedStep && HasSyncedTransformChange( from, to ) )
			_mixedStep = true;

		if ( from.Position != to.Position ) _stepFrom.Position = to.Position;

		// Exact, or many tiny turns in one step would be sent as a pose we've already left
		if ( !from.Rotation.Equals( to.Rotation ) ) _stepFrom.Rotation = to.Rotation;
		if ( from.Scale != to.Scale ) _stepFrom.Scale = to.Scale;
	}

	/// <summary>
	/// Creates and mixed frame/step edits share a frame timestamp. Sample the channels
	/// still moving between steps at that time, including on a headless host.
	/// </summary>
	internal Transform SampleLocal( double time )
	{
		var target = GameObject.Transform.TargetLocal;
		if ( IsProxy || !IsInterpolatingStep( time ) )
			return target;

		var fraction = (float)((time - _stepStart) / (_stepEnd - _stepStart));
		return Transform.Lerp( _stepFrom, target, fraction, true );
	}

	bool IsInterpolatingStep( double time ) => time >= _stepStart && time < _stepEnd && !GameObject.Flags.Contains( GameObjectFlags.NoInterpolation );

	/// <summary>
	/// All transform channels share one timestamp. Only a pose authored entirely
	/// by the packet's last fixed step can use its simulation time.
	/// </summary>
	Transform CaptureTransform( double sendTime, double fixedTime )
	{
		if ( !IsInterpolatingStep( sendTime ) )
			return GameObject.Transform.TargetLocal;

		if ( _mixedStep || _stepStart != fixedTime )
			return SampleLocal( sendTime );

		LocalSnapshotState.FixedTransform = true;

		// If a frame edit follows this send in the same step, sampling from the
		// old pose would rewind channels that have already reached their target.
		_stepFrom = GameObject.Transform.TargetLocal;
		return _stepFrom;
	}

	/// <summary>
	/// How far a step of our local position goes in the world. A scaled up parent scales up the error.
	/// </summary>
	float PositionScale()
	{
		if ( GameObject.Parent is not { } parent || parent is Scene )
			return 1;

		var scale = parent.WorldScale;
		return MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
	}

	void WriteTransform( double sendTime, double fixedTime )
	{
		var transform = CaptureTransform( sendTime, fixedTime );
		var flags = LocalSnapshotState.Flags;
		Span<byte> encoded = stackalloc byte[Math.Max( SnapshotWire.MaxPositionSize, SnapshotWire.MaxRotationSize )];

		if ( (flags & NetworkFlags.NoPositionSync) == 0 )
		{
			var length = SnapshotWire.WritePosition( encoded, transform.Position, PositionScale() );
			LocalSnapshotState.AddEncoded( _snapshotCache, SnapshotPositionSlot, encoded[..length], LocalSnapshotState.HashFlags.All );
		}
		else
		{
			LocalSnapshotState.Remove( SnapshotPositionSlot );
		}

		if ( (flags & NetworkFlags.NoRotationSync) == 0 )
		{
			var length = SnapshotWire.WriteRotation( encoded, transform.Rotation );
			LocalSnapshotState.AddEncoded( _snapshotCache, SnapshotRotationSlot, encoded[..length], LocalSnapshotState.HashFlags.All );
		}
		else
		{
			LocalSnapshotState.Remove( SnapshotRotationSlot );
		}

		if ( (flags & NetworkFlags.NoScaleSync) == 0 )
			LocalSnapshotState.AddCached( _snapshotCache, SnapshotScaleSlot, transform.Scale, LocalSnapshotState.HashFlags.All );
		else
			LocalSnapshotState.Remove( SnapshotScaleSlot );

		LocalSnapshotState.AddCached( _snapshotCache, SnapshotInterpolationSlot, _clearInterpolationFlag );
		_clearInterpolationFlag = false;
	}

	void ReadTransform( DeltaSnapshot snapshot )
	{
		snapshot.TryGetValue<bool>( SnapshotInterpolationSlot, out var clearInterpolation );

		var didTransformChange = false;
		var transform = GameObject.Transform.TargetLocal;

		if ( snapshot.TryGetBytes( SnapshotPositionSlot, out var position ) )
		{
			didTransformChange = true;
			transform.Position = SnapshotWire.ReadPosition( position );
		}

		if ( snapshot.TryGetBytes( SnapshotRotationSlot, out var rotation ) )
		{
			didTransformChange = true;
			transform.Rotation = SnapshotWire.ReadRotation( rotation );
		}

		if ( snapshot.TryGetValue<Vector3>( SnapshotScaleSlot, out var scale ) )
		{
			didTransformChange = true;
			transform.Scale = scale;
		}

		if ( didTransformChange )
		{
			GameObject.Transform.FromNetwork( transform, clearInterpolation, snapshot.TransformTime );
		}
		else if ( clearInterpolation )
		{
			GameObject.Transform.ClearLocalInterpolation();
		}
	}
}
