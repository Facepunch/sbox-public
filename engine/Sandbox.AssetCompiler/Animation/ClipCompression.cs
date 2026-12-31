using System.Numerics;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Packs the tracks of a clip: what never changes is stored once, and the rest as 16 bit numbers over the range it
/// covers, frame by frame.
/// </summary>
static class ClipCompression
{
	/// <summary>A smaller change than this isn't one.</summary>
	const float StillDistance = 1e-5f;
	const float StillRotation = 1e-4f;

	/// <summary>The size of a range that covers one value.</summary>
	const float StillRange = 0.1f;

	readonly record struct Range( float Start, float Length )
	{
		public static Range Of( float start, float size ) => new( start, size <= StillDistance ? StillRange : size );

		public ushort Encode( float value ) => (ushort)(Math.Clamp( (value - Start) / Length, 0, 1 ) * ushort.MaxValue + 0.5f);

		public Kv3Value ToKv3() => new Kv3ObjectValue { { "m_flRangeStart", Start }, { "m_flRangeLength", Length } };
	}

	readonly record struct BoneSettings( Range X, Range Y, Range Z, Range Scale, Quaternion Rotation, bool StillRotation, bool StillPosition, bool StillScale )
	{
		public int Size => (StillRotation ? 0 : 3) + (StillPosition ? 0 : 3) + (StillScale ? 0 : 1);

		public static BoneSettings For( ReadOnlySpan<BoneTransform> track )
		{
			var first = track[0].Tidy();
			var (low, high) = (first.Position, first.Position);
			var (smallest, largest) = (first.Scale, first.Scale);
			var stillRotation = true;
			foreach ( ref readonly var transform in track )
			{
				low = Vector3.Min( low, transform.Position );
				high = Vector3.Max( high, transform.Position );
				smallest = MathF.Min( smallest, transform.Scale );
				largest = MathF.Max( largest, transform.Scale );
				stillRotation = stillRotation && IsSame( first.Rotation, transform.Rotation );
			}

			var size = high - low;
			var stillPosition = size.x <= StillDistance && size.y <= StillDistance && size.z <= StillDistance;
			var stillScale = largest - smallest <= StillDistance;
			var start = stillPosition ? first.Position : low;
			return new( Range.Of( start.x, size.x ), Range.Of( start.y, size.y ), Range.Of( start.z, size.z ),
				Range.Of( stillScale ? first.Scale : smallest, largest - smallest ),
				stillRotation ? first.Rotation : Quaternion.Identity, stillRotation, stillPosition, stillScale );
		}

		static bool IsSame( Quaternion a, Quaternion b )
		{
			var other = BoneMath.Align( a, b );
			return MathF.Abs( a.X - other.X ) <= ClipCompression.StillRotation && MathF.Abs( a.Y - other.Y ) <= ClipCompression.StillRotation
				&& MathF.Abs( a.Z - other.Z ) <= ClipCompression.StillRotation && MathF.Abs( a.W - other.W ) <= ClipCompression.StillRotation;
		}

		public Kv3Value ToKv3( int offset ) => new Kv3ObjectValue
		{
			{ "m_translationRangeX", X.ToKv3() },
			{ "m_translationRangeY", Y.ToKv3() },
			{ "m_translationRangeZ", Z.ToKv3() },
			{ "m_scaleRange", Scale.ToKv3() },
			{ "m_nTrackReadOffset", offset },
			{ "m_constantRotation", Kv3Format.Quaternion( Rotation ) },
			{ "m_bIsRotationStatic", StillRotation },
			{ "m_bIsTranslationStatic", StillPosition },
			{ "m_bIsScaleStatic", StillScale },
		};
	}

	/// <summary>Adds every bone at every frame to a compiled clip.</summary>
	public static void WritePose( Kv3ObjectValue clip, BoneTransform[][] tracks )
	{
		var settings = tracks.Select( x => BoneSettings.For( x ) ).ToArray();
		var described = new Kv3ArrayValue();
		var size = 0;
		foreach ( var bone in settings )
		{
			described.Add( bone.ToKv3( size ) );
			size += bone.Size;
		}

		var frames = tracks[0].Length;
		var data = new ushort[checked(size * frames)];
		var at = 0;
		for ( var frame = 0; frame < frames; frame++ )
		{
			for ( var bone = 0; bone < tracks.Length; bone++ )
			{
				ref readonly var transform = ref tracks[bone][frame];
				ref readonly var track = ref settings[bone];
				if ( !track.StillRotation )
				{
					EncodeRotation( transform.Rotation, data.AsSpan( at, 3 ) );
					at += 3;
				}
				if ( !track.StillPosition )
				{
					data[at++] = track.X.Encode( transform.Position.x );
					data[at++] = track.Y.Encode( transform.Position.y );
					data[at++] = track.Z.Encode( transform.Position.z );
				}
				if ( !track.StillScale ) data[at++] = track.Scale.Encode( transform.Scale );
			}
		}

		clip.Add( "m_trackCompressionSettings", described );
		clip.Add( "m_compressedPoseData", Numbers( data ) );
		clip.Add( "m_compressedPoseOffsets", Offsets( size, frames ) );
	}

	/// <summary>One set of float channels at every frame.</summary>
	public static Kv3Value Channels( string id, ReadOnlySpan<float[]> tracks )
	{
		var ranges = new Range[tracks.Length];
		var still = new bool[tracks.Length];
		var described = new Kv3ArrayValue();
		for ( var i = 0; i < tracks.Length; i++ )
		{
			var (low, high) = (tracks[i].Min(), tracks[i].Max());
			still[i] = high - low <= StillDistance;
			ranges[i] = Range.Of( still[i] ? tracks[i][0] : low, high - low );
			described.Add( new Kv3ObjectValue { { "m_range", ranges[i].ToKv3() }, { "m_bIsStatic", still[i] } } );
		}

		var frames = tracks[0].Length;
		var size = still.Count( x => !x );
		var data = new ushort[size * frames];
		var at = 0;
		for ( var frame = 0; frame < frames; frame++ )
		{
			for ( var i = 0; i < tracks.Length; i++ )
			{
				if ( !still[i] ) data[at++] = ranges[i].Encode( tracks[i][frame] );
			}
		}
		return new Kv3ObjectValue { { "m_setID", id }, { "m_channelSettings", described }, { "m_compressedData", Numbers( data ) }, { "m_compressedOffsets", Offsets( size, frames ) } };
	}

	static Kv3Value Numbers( ushort[] data ) => new Kv3ArrayValue( [.. data.Select( x => (Kv3Value)(int)x )] );

	static Kv3Value Offsets( int size, int frames ) => new Kv3ArrayValue( [.. Enumerable.Range( 0, frames ).Select( x => (Kv3Value)(x * size) )] );

	/// <summary>
	/// Leaves out the largest component, which the others give back, and stores those in 15 bits each. The two bits left
	/// over say which one it was.
	/// </summary>
	public static void EncodeRotation( Quaternion rotation, Span<ushort> encoded )
	{
		const float Largest = 0.70710678118f;
		Span<float> values = [rotation.X, rotation.Y, rotation.Z, rotation.W];
		var left = 0;
		for ( var i = 1; i < 4; i++ )
		{
			if ( MathF.Abs( values[i] ) > MathF.Abs( values[left] ) ) left = i;
		}

		var sign = values[left] < 0 ? -1 : 1;
		var at = 0;
		for ( var i = 0; i < 4; i++ )
		{
			if ( i != left ) encoded[at++] = (ushort)Math.Clamp( (int)((values[i] * sign + Largest) * (0x7FFF / (Largest * 2)) + 0.5f), 0, 0x7FFF );
		}
		if ( (left & 2) != 0 ) encoded[0] |= 0x8000;
		if ( (left & 1) != 0 ) encoded[1] |= 0x8000;
	}
}
