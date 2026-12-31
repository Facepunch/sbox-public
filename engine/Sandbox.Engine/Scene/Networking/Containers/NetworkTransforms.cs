using Sandbox.Network;

namespace Sandbox;

/// <summary>
/// A <see cref="NetworkTable{Transform}"/> containing <see cref="Transform">Transforms</see> but each component of the transform
/// is added to a <see cref="DeltaSnapshot"/>.
/// </summary>
internal class NetworkTransforms : NetworkTable<Transform>
{
	private Dictionary<int, (int Position, int Rotation, int Scale)> _componentHashes { get; set; } = new();

	private void UpdateComponentHashes( int key )
	{
		if ( _componentHashes.ContainsKey( key ) )
			return;

		var subSlot = $"{_parentSlot}.{key}";

		_componentHashes[key] = (
			$"{subSlot}.position".FastHash(),
			$"{subSlot}.rotation".FastHash(),
			$"{subSlot}.scale".FastHash()
		);
	}

	private readonly SnapshotValueCache _snapshotCache = new();

	protected override void WriteSnapshot( int slot, LocalSnapshotState state )
	{
		Span<byte> encoded = stackalloc byte[Math.Max( SnapshotWire.MaxPositionSize, SnapshotWire.MaxRotationSize )];

		foreach ( var (key, transform) in Table )
		{
			UpdateComponentHashes( key );

			var hashes = _componentHashes[key];

			// At the precision of a network object's own transform, see SnapshotWire. Physics bodies are in world space, no parent scale makes the steps bigger
			state.AddEncoded( _snapshotCache, hashes.Position, encoded[..SnapshotWire.WritePosition( encoded, transform.Position )], LocalSnapshotState.HashFlags.All );
			state.AddEncoded( _snapshotCache, hashes.Rotation, encoded[..SnapshotWire.WriteRotation( encoded, transform.Rotation )], LocalSnapshotState.HashFlags.All );
			state.AddCached( _snapshotCache, hashes.Scale, transform.Scale, LocalSnapshotState.HashFlags.All );
		}
	}

	protected override bool IsValidValue( in Transform value ) => value.IsValid;

	protected override void ReadSnapshot( int slot, DeltaSnapshot snapshot )
	{
		foreach ( var key in Keys )
		{
			UpdateComponentHashes( key );

			var hashes = _componentHashes[key];
			// A new key can receive a partial update first if its initial packet was lost.
			var transform = Table.GetValueOrDefault( key, Transform.Zero );
			var didTransformChange = false;

			if ( snapshot.TryGetBytes( hashes.Position, out var position ) )
			{
				transform.Position = SnapshotWire.ReadPosition( position );
				didTransformChange = true;
			}

			if ( snapshot.TryGetBytes( hashes.Rotation, out var rotation ) )
			{
				transform.Rotation = SnapshotWire.ReadRotation( rotation );
				didTransformChange = true;
			}

			if ( snapshot.TryGetValue<Vector3>( hashes.Scale, out var scale ) )
			{
				transform.Scale = scale;
				didTransformChange = true;
			}

			if ( !didTransformChange || !IsValidValue( transform ) )
				continue;

			Table[key] = transform;
			Serialized.Remove( key );
		}
	}

	protected override void OnCleared()
	{
		_componentHashes.Clear();
		_snapshotCache.Clear();
	}

	protected override void OnKeyRemoved( int key )
	{
		if ( _componentHashes.TryGetValue( key, out var hashes ) )
		{
			_snapshotCache.Remove( hashes.Position );
			_snapshotCache.Remove( hashes.Rotation );
			_snapshotCache.Remove( hashes.Scale );
		}

		_componentHashes.Remove( key );
	}

	protected override void OnInit( int slot )
	{
		// NetworkTable might be reinitialized under a new parent slot(?!) - invalidate _componentHashes so the new parent slot is used
		_componentHashes.Clear();
		_snapshotCache.Clear();

		foreach ( var key in Keys )
		{
			UpdateComponentHashes( key );
		}
	}
}
