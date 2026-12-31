using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>How a segment's values are packed. The numbers are places in the list of decoders every model's animation has.</summary>
enum SegmentFormat : short
{
	StillFloat = 0,
	Float = 1,
	StillHalfVector = 2,
	StillVector = 3,
	HalfVector = 4,
	OffsetVector = 5,
	Vector = 6,
	StillRotation = 7,
	Rotation = 8,
	FullRotation = 9,
}

/// <summary>
/// A few bones' positions, rotations or sizes, or a few morphs, over a range of frames, all packed the same way. What the
/// engine decodes at once.
/// </summary>
/// <param name="Channel">Which of the model's channels its elements are in.</param>
/// <param name="Mask">Has a bit for each part of the channel it has anything of.</param>
/// <param name="Frames">How many different frames it can be decoded at.</param>
sealed record AnimationSegment( int Channel, uint Mask, int Frames, byte[] Data );

/// <summary>Packs elements of one channel over a range of frames, each in the smallest format that's close enough.</summary>
static class SegmentPacking
{
	/// <summary>How far packing can move a bone, in inches.</summary>
	const float Tolerance = 0.001f;

	/// <summary>What the engine has room for when it decodes a segment, in bytes.</summary>
	const int MaxDecodedSize = 124;

	const int HeaderSize = 8;

	/// <summary>Every kind the engine has, with the type of its values. Files list them all, whichever are used.</summary>
	public static readonly IReadOnlyList<(string Name, int Type)> Decoders =
	[
		("CCompressedStaticFloat", 1), ("CCompressedFullFloat", 1),
		("CCompressedStaticVector3", 3), ("CCompressedStaticFullVector3", 3), ("CCompressedAnimVector3", 3), ("CCompressedDeltaVector3", 3), ("CCompressedFullVector3", 3),
		("CCompressedStaticQuaternion", 4), ("CCompressedAnimQuaternion", 4), ("CCompressedFullQuaternion", 4),
		("CCompressedStaticChar", 5), ("CCompressedFullChar", 5), ("CCompressedStaticInt", 5), ("CCompressedFullShort", 5), ("CCompressedStaticInt", 5), ("CCompressedFullInt", 5),
		("CCompressedStaticBool", 6), ("CCompressedFullBool", 6), ("CCompressedStaticColor32", 9), ("CCompressedFullColor32", 9),
		("CCompressedStaticVector2D", 25), ("CCompressedFullVector2D", 25), ("CCompressedStaticVector4D", 27), ("CCompressedFullVector4D", 27),
	];

	/// <summary>Packs one value per frame for each element of a channel.</summary>
	/// <param name="ids">What each element is numbered in the model.</param>
	/// <param name="masks">Which part of the channel each element is in.</param>
	public static void Floats( List<AnimationSegment> segments, int channel, ReadOnlySpan<int> ids, ReadOnlySpan<uint> masks, float[][] tracks, int start, int count )
	{
		var formats = new SegmentFormat[tracks.Length];
		for ( var i = 0; i < tracks.Length; i++ )
			formats[i] = tracks[i].AsSpan( start, count ).ContainsAnyExcept( tracks[i][start] ) ? SegmentFormat.Float : SegmentFormat.StillFloat;

		foreach ( var (format, elements) in Group( formats, sizeof( float ) ) )
		{
			var frames = format == SegmentFormat.StillFloat ? 1 : count;
			var data = Begin( format, 1, ids, elements, frames * elements.Length * sizeof( float ) );
			var values = MemoryMarshal.Cast<byte, float>( data.AsSpan( HeaderSize + elements.Length * 2 ) );
			for ( var frame = 0; frame < frames; frame++ )
			{
				for ( var i = 0; i < elements.Length; i++ ) values[frame * elements.Length + i] = tracks[elements[i]][start + frame];
			}
			segments.Add( new( channel, MaskOf( masks, elements ), frames, data ) );
		}
	}

	public static void Positions( List<AnimationSegment> segments, int channel, ReadOnlySpan<int> ids, ReadOnlySpan<uint> masks, BoneTransform[][] bones, int start, int count )
	{
		var formats = new SegmentFormat[bones.Length];
		for ( var i = 0; i < bones.Length; i++ ) formats[i] = FormatOf( bones[i].AsSpan( start, count ) );

		foreach ( var (format, elements) in Group( formats, 3 * sizeof( float ) ) )
		{
			var isStill = format is SegmentFormat.StillHalfVector or SegmentFormat.StillVector;
			var frames = isStill ? 1 : count;
			var size = format switch
			{
				SegmentFormat.StillVector or SegmentFormat.Vector => 12 * frames,
				SegmentFormat.OffsetVector => 12 + 6 * frames,
				_ => 6 * frames,
			};
			var data = Begin( format, 3, ids, elements, size * elements.Length );
			var values = data.AsSpan( HeaderSize + elements.Length * 2 );

			if ( format == SegmentFormat.OffsetVector )
			{
				foreach ( var element in elements ) WriteVector( ref values, bones[element][start].Position );
			}
			for ( var frame = start; frame < start + frames; frame++ )
			{
				foreach ( var element in elements )
				{
					var position = bones[element][frame].Position;
					if ( format is SegmentFormat.StillVector or SegmentFormat.Vector ) WriteVector( ref values, position );
					else WriteHalves( ref values, format == SegmentFormat.OffsetVector ? position - bones[element][start].Position : position );
				}
			}
			segments.Add( new( channel, MaskOf( masks, elements ), frames, data ) );
		}
	}

	/// <param name="exact">As they are, for poses that others are subtracted from and added to.</param>
	public static void Rotations( List<AnimationSegment> segments, int channel, ReadOnlySpan<int> ids, ReadOnlySpan<uint> masks, BoneTransform[][] bones, int start, int count, bool exact )
	{
		var formats = new SegmentFormat[bones.Length];
		for ( var i = 0; i < bones.Length; i++ ) formats[i] = exact ? SegmentFormat.FullRotation : IsStill( bones[i].AsSpan( start, count ) ) ? SegmentFormat.StillRotation : SegmentFormat.Rotation;

		foreach ( var (format, elements) in Group( formats, 4 * sizeof( float ) ) )
		{
			var frames = format == SegmentFormat.StillRotation ? 1 : count;
			var data = Begin( format, 4, ids, elements, (format == SegmentFormat.FullRotation ? 16 : 6) * frames * elements.Length );
			var values = data.AsSpan( HeaderSize + elements.Length * 2 );
			for ( var frame = start; frame < start + frames; frame++ )
			{
				foreach ( var element in elements )
				{
					var rotation = bones[element][frame].Rotation;
					if ( format == SegmentFormat.FullRotation )
					{
						MemoryMarshal.Write( values, rotation );
						values = values[16..];
						continue;
					}
					var (a, b, c) = Pack( rotation );
					BinaryPrimitives.WriteUInt16LittleEndian( values, a );
					BinaryPrimitives.WriteUInt16LittleEndian( values[2..], b );
					BinaryPrimitives.WriteUInt16LittleEndian( values[4..], c );
					values = values[6..];
				}
			}
			segments.Add( new( channel, MaskOf( masks, elements ), frames, data ) );
		}
	}

	/// <summary>Elements packed the same way, as many at a time as the engine can decode.</summary>
	static IEnumerable<(SegmentFormat Format, int[] Elements)> Group( SegmentFormat[] formats, int decodedSize )
	{
		foreach ( var format in formats.Distinct().Order() )
		{
			foreach ( var elements in Enumerable.Range( 0, formats.Length ).Where( x => formats[x] == format ).Chunk( MaxDecodedSize / decodedSize ) ) yield return (format, elements);
		}
	}

	static byte[] Begin( SegmentFormat format, short type, ReadOnlySpan<int> ids, int[] elements, int size )
	{
		var total = HeaderSize + elements.Length * 2 + size;

		// Its size is written in 16 bits. The engine doesn't read it, and longer ones than fit have always wrapped
		var data = new byte[total];
		BinaryPrimitives.WriteInt16LittleEndian( data, (short)format );
		BinaryPrimitives.WriteInt16LittleEndian( data.AsSpan( 2 ), type );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 4 ), (ushort)elements.Length );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 6 ), (ushort)total );
		for ( var i = 0; i < elements.Length; i++ ) BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( HeaderSize + i * 2 ), checked((ushort)ids[elements[i]]) );
		return data;
	}

	static uint MaskOf( ReadOnlySpan<uint> masks, int[] elements )
	{
		var mask = 0u;
		foreach ( var element in elements ) mask |= masks[element];
		return mask;
	}

	static SegmentFormat FormatOf( ReadOnlySpan<BoneTransform> track )
	{
		var first = track[0].Position;
		var (still, stillHalf, half, offset) = (true, true, true, true);
		foreach ( ref readonly var transform in track )
		{
			var position = transform.Position;
			var packed = Halves( position );
			still &= Near( position, first );
			stillHalf &= Near( packed, first );
			half &= Near( packed, position );
			offset &= Near( first + Halves( position - first ), position );
		}
		return stillHalf ? SegmentFormat.StillHalfVector : still ? SegmentFormat.StillVector : half ? SegmentFormat.HalfVector : offset ? SegmentFormat.OffsetVector : SegmentFormat.Vector;
	}

	static bool Near( Vector3 a, Vector3 b ) => (a - b).LengthSquared <= Tolerance * Tolerance;

	static Vector3 Halves( Vector3 value ) => new( (float)(Half)value.x, (float)(Half)value.y, (float)(Half)value.z );

	static bool IsStill( ReadOnlySpan<BoneTransform> track )
	{
		var first = Pack( track[0].Rotation );
		foreach ( ref readonly var transform in track )
		{
			if ( Pack( transform.Rotation ) != first ) return false;
		}
		return true;
	}

	static void WriteVector( ref Span<byte> to, Vector3 value )
	{
		MemoryMarshal.Write( to, value );
		to = to[12..];
	}

	static void WriteHalves( ref Span<byte> to, Vector3 value )
	{
		BinaryPrimitives.WriteHalfLittleEndian( to, (Half)value.x );
		BinaryPrimitives.WriteHalfLittleEndian( to[2..], (Half)value.y );
		BinaryPrimitives.WriteHalfLittleEndian( to[4..], (Half)value.z );
		to = to[6..];
	}

	/// <summary>
	/// A rotation in 48 bits: which component is the largest and its sign, and 15 bits for each of the others, which are
	/// never past 0.7071.
	/// </summary>
	public static (ushort A, ushort B, ushort C) Pack( Quaternion rotation )
	{
		const int Middle = 16384;
		const float Steps = 23168;

		var largest = 0;
		for ( var i = 1; i < 4; i++ )
		{
			if ( MathF.Abs( rotation[largest] ) < MathF.Abs( rotation[i] ) ) largest = i;
		}

		int Component( int after ) => Math.Clamp( (int)MathF.Round( rotation[(largest + after) % 4] * Steps ) + Middle, 0, 32767 );
		var first = (largest + 1) % 4;
		return ((ushort)(Component( 1 ) | (first > 1 ? 0x8000 : 0)), (ushort)(Component( 2 ) | ((first & 1) << 15)), (ushort)(Component( 3 ) | (rotation[largest] < 0 ? 0x8000 : 0)));
	}
}

/// <summary>Every different segment of a model's animations. Many have the same still bones, and share them.</summary>
sealed class SegmentPool
{
	readonly Dictionary<UInt128, List<int>> byHash = [];
	readonly List<AnimationSegment> segments = [];

	public int Add( AnimationSegment segment )
	{
		var hash = XxHash128.HashToUInt128( segment.Data, segment.Channel );
		if ( !byHash.TryGetValue( hash, out var same ) ) byHash.Add( hash, same = [] );
		foreach ( var index in same )
		{
			if ( segments[index].Channel == segment.Channel && segments[index].Data.AsSpan().SequenceEqual( segment.Data ) ) return index;
		}
		same.Add( segments.Count );
		segments.Add( segment );
		return segments.Count - 1;
	}

	/// <summary>Each segment has as many numbers of its own as it has frames, which the engine caches what it decodes by.</summary>
	public void Write( Kv3ObjectValue animation )
	{
		var next = 0;
		var list = new Kv3ArrayValue();
		foreach ( var segment in segments )
		{
			list.Add( new Kv3ObjectValue
			{
				{ "m_nUniqueFrameIndex", next },
				{ "m_nLocalElementMasks", (ulong)segment.Mask },
				{ "m_nLocalChannel", segment.Channel },
				{ "m_container", new Kv3BlobValue( segment.Data ) },
			} );
			next = checked(next + segment.Frames);
		}
		animation.Add( "m_nMaxUniqueFrameIndex", next );
		animation.Add( "m_segmentArray", list );
	}
}
