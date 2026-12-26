namespace Sandbox;

public sealed partial class WaterBody
{
	static readonly List<WaterCutout> _cutoutQueries = [];
	readonly List<WaterCutout> _cutouts = [];
	WaterCutout.Data[] _cutoutData = [];
	GpuBuffer<WaterCutout.Data> _cutoutBuffer;
	int _cutoutsUploaded;
	int _activeCutoutCount;

	/// <summary>
	/// Whether a world position lies inside any active <see cref="WaterCutout"/> in this scene.
	/// </summary>
	internal bool IsCutOut( Vector3 worldPosition )
	{
		if ( Scene is null )
			return false;

		_cutoutQueries.Clear();
		Scene.GetAll( _cutoutQueries );
		bool cutOut = false;
		foreach ( var cutout in _cutoutQueries )
		{
			if ( cutout.IsValidVolume && cutout.Contains( worldPosition ) )
			{
				cutOut = true;
				break;
			}
		}
		_cutoutQueries.Clear();
		return cutOut;
	}

	/// <summary>
	/// Subtract active <see cref="WaterCutout"/> intervals along the segment from <paramref name="foot"/>
	/// to <paramref name="head"/> from the submerged parameter interval [<paramref name="from"/>, <paramref name="to"/>].
	/// Uses stack-allocated intervals so swimming updates never allocate.
	/// </summary>
	internal float SubtractCutouts( Vector3 foot, Vector3 head, float from, float to )
	{
		if ( to <= from )
			return 0;

		if ( Scene is null )
			return to - from;

		_cutoutQueries.Clear();
		Scene.GetAll( _cutoutQueries );
		if ( _cutoutQueries.Count == 0 )
			return to - from;

		const int MaxIntervals = 32;
		Span<(float Start, float End)> intervals = stackalloc (float, float)[MaxIntervals];
		Span<(float Start, float End)> next = stackalloc (float, float)[MaxIntervals];
		int count = 1;
		intervals[0] = (from, to);

		foreach ( var cutout in _cutoutQueries )
		{
			if ( !cutout.IsValidVolume || !cutout.ClipSegment( foot, head, out float enter, out float exit ) )
				continue;

			int nextCount = 0;
			for ( int i = 0; i < count; i++ )
			{
				var (a, b) = intervals[i];
				if ( exit <= a || enter >= b )
				{
					if ( nextCount < MaxIntervals )
						next[nextCount++] = (a, b);
					continue;
				}

				if ( enter > a && nextCount < MaxIntervals )
					next[nextCount++] = (a, enter);
				if ( exit < b && nextCount < MaxIntervals )
					next[nextCount++] = (exit, b);
			}

			count = nextCount;
			if ( count == 0 )
				break;

			next[..count].CopyTo( intervals );
		}

		_cutoutQueries.Clear();

		float submerged = 0;
		for ( int i = 0; i < count; i++ )
			submerged += intervals[i].End - intervals[i].Start;

		return MathF.Max( 0, submerged );
	}

	/// <summary>
	/// Bind active cutouts overlapping this body. Reuses staging storage without per-frame allocations
	/// and uploads only when cutout transforms or settings change.
	/// </summary>
	void SetCutoutAttributes( SurfaceAttributes attributes )
	{
		_cutouts.Clear();
		Scene.GetAll( _cutouts );
		for ( int i = _cutouts.Count - 1; i >= 0; i-- )
		{
			if ( !_cutouts[i].OverlapsWater( this ) )
				_cutouts.RemoveAt( i );
		}

		int count = _cutouts.Count;
		_activeCutoutCount = count;
		attributes.Set( "WaterCutoutCount", count );
		if ( count == 0 )
		{
			attributes.Set( "WaterCutouts", (GpuBuffer)null );
			DestroyCutoutBuffer();
			return;
		}

		if ( _cutoutBuffer is null || _cutoutBuffer.ElementCount < count )
		{
			_cutoutBuffer?.Dispose();
			int capacity = (int)MathF.Pow( 2, MathF.Ceiling( MathF.Log2( count ) ) );
			_cutoutData = new WaterCutout.Data[capacity];
			_cutoutBuffer = new GpuBuffer<WaterCutout.Data>( capacity );
			_cutoutsUploaded = 0;
		}

		bool changed = count != _cutoutsUploaded;
		for ( int i = 0; i < count; i++ )
		{
			var data = _cutouts[i].GetData();
			if ( !changed && !SameCutout( data, _cutoutData[i] ) )
				changed = true;
			_cutoutData[i] = data;
		}

		if ( changed )
		{
			_cutoutBuffer.SetData( _cutoutData.AsSpan( 0, count ) );
			_cutoutsUploaded = count;
		}
		attributes.Set( "WaterCutouts", _cutoutBuffer );
	}

	/// <summary>
	/// Share the body's uploaded cutout buffer with underwater sediment rendering.
	/// </summary>
	void BindCutoutAttributes( RenderAttributes attributes )
	{
		attributes.Set( "WaterCutoutCount", _activeCutoutCount );
		attributes.Set( "WaterCutouts", _activeCutoutCount > 0 ? _cutoutBuffer : (GpuBuffer)null );
	}

	static bool SameCutout( in WaterCutout.Data a, in WaterCutout.Data b )
		=> System.Runtime.InteropServices.MemoryMarshal.AsBytes( new ReadOnlySpan<WaterCutout.Data>( in a ) )
			.SequenceEqual( System.Runtime.InteropServices.MemoryMarshal.AsBytes( new ReadOnlySpan<WaterCutout.Data>( in b ) ) );

	void DestroyCutoutBuffer()
	{
		_cutoutBuffer?.Dispose();
		_cutoutBuffer = null;
		_cutoutData = [];
		_cutoutsUploaded = 0;
		_activeCutoutCount = 0;
	}

	/// <summary>
	/// Release the body's GPU cutout buffer and retained component references.
	/// </summary>
	void DestroyCutouts()
	{
		DestroyCutoutBuffer();
		_cutouts.Clear();
	}
}
