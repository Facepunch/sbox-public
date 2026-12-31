using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

using Vector4 = System.Numerics.Vector4;

[Flags]
public enum Channels
{
	None = 0,
	Red = 1,
	Green = 2,
	Blue = 4,
	Alpha = 8,
	Color = Red | Green | Blue,
	All = Color | Alpha,
}

/// <summary>
/// A picture, or a stack of them, with every channel as its own array of floats. A channel a picture doesn't have is one
/// value for all of it: black, or opaque alpha.
/// </summary>
public sealed class FloatImage
{
	/// <summary>Below this many texels, splitting the work across threads costs more than it saves.</summary>
	const int ParallelTexels = 32768;

	/// <summary>The most a side can have, as sides are stored in 16 bits.</summary>
	public const int MaxSize = 65535;

	readonly float[][] data = new float[4][];
	readonly float[] constants = [0, 0, 0, 1];

	public FloatImage( int width, int height, int depth = 1, Channels channels = Channels.All )
	{
		if ( width <= 0 || height <= 0 || depth <= 0 || width > MaxSize || height > MaxSize || depth > MaxSize || (long)width * height * depth > Array.MaxLength / 4 )
			throw new CompileException( $"Can't make an image of {width}x{height}x{depth}" );

		Width = width;
		Height = height;
		Depth = depth;
		for ( var c = 0; c < 4; c++ )
		{
			if ( ((int)channels & (1 << c)) != 0 ) data[c] = new float[Texels];
		}
	}

	public int Width { get; }
	public int Height { get; }
	public int Depth { get; }

	public int Texels => Width * Height * Depth;
	public int Largest => Math.Max( Width, Math.Max( Height, Depth ) );

	/// <summary>A channel's texels, left to right and top to bottom. Null when it's one value.</summary>
	public float[] this[int channel] => data[channel];

	public bool Has( int channel ) => data[channel] is not null;

	/// <summary>The channels with texels of their own.</summary>
	public Channels Present
	{
		get
		{
			var present = Channels.None;
			for ( var c = 0; c < 4; c++ ) if ( Has( c ) ) present |= (Channels)(1 << c);
			return present;
		}
	}

	public bool HasAll( Channels channels ) => (Present & channels) == channels;

	public bool IsPowerOfTwo => BitOperations.IsPow2( Width ) && BitOperations.IsPow2( Height ) && BitOperations.IsPow2( Depth );

	public bool SameSize( FloatImage other ) => Width == other.Width && Height == other.Height && Depth == other.Depth;

	/// <summary>What a channel without texels of its own is.</summary>
	public float Constant( int channel ) => constants[channel];

	/// <summary>Makes a channel one value.</summary>
	public void SetConstant( int channel, float value )
	{
		data[channel] = null;
		constants[channel] = value;
	}

	/// <summary>Gives a channel these texels.</summary>
	public void SetChannel( int channel, float[] texels )
	{
		if ( texels.Length != Texels ) throw new ArgumentException( "Not one value for each texel" );
		data[channel] = texels;
	}

	/// <summary>A channel's texels, which start as what it was when it had none.</summary>
	public float[] Require( int channel )
	{
		if ( data[channel] is { } present ) return present;
		var texels = new float[Texels];
		if ( constants[channel] != 0 ) Array.Fill( texels, constants[channel] );
		return data[channel] = texels;
	}

	public int Index( int x, int y, int z = 0 ) => (z * Height + y) * Width + x;

	public float this[int channel, int index] => data[channel] is { } texels ? texels[index] : constants[channel];

	/// <summary>A row of a channel, or an empty span when it's one value.</summary>
	public Span<float> Row( int channel, int y, int z = 0 ) => data[channel] is { } texels ? texels.AsSpan( Index( 0, y, z ), Width ) : default;

	public Vector4 Texel( int index ) => new( this[0, index], this[1, index], this[2, index], this[3, index] );

	public FloatImage Clone()
	{
		var copy = new FloatImage( Width, Height, Depth, Channels.None );
		for ( var c = 0; c < 4; c++ )
		{
			copy.data[c] = (float[])data[c]?.Clone();
			copy.constants[c] = constants[c];
		}
		return copy;
	}

	/// <summary>An empty image with this one's channels and constants.</summary>
	public FloatImage Like( int width, int height, int depth )
	{
		var image = new FloatImage( width, height, depth, Present );
		constants.CopyTo( image.constants, 0 );
		return image;
	}

	/// <summary>One slice of a volume. Shares nothing with it.</summary>
	public FloatImage Slice( int z )
	{
		var image = Like( Width, Height, 1 );
		for ( var c = 0; c < 4; c++ )
		{
			if ( Has( c ) ) data[c].AsSpan( z * Width * Height, Width * Height ).CopyTo( image.data[c] );
		}
		return image;
	}

	/// <summary>Stacks images of one size into a volume.</summary>
	public static FloatImage Stack( IReadOnlyList<FloatImage> slices )
	{
		var first = slices[0];
		var image = new FloatImage( first.Width, first.Height, slices.Count, slices.Aggregate( Channels.None, ( all, x ) => all | x.Present ) );
		var size = first.Width * first.Height;
		for ( var c = 0; c < 4; c++ )
		{
			if ( !image.Has( c ) ) continue;
			for ( var z = 0; z < slices.Count; z++ )
			{
				var target = image.data[c].AsSpan( z * size, size );
				if ( slices[z].Has( c ) ) slices[z].data[c].CopyTo( target );
				else target.Fill( slices[z].constants[c] );
			}
		}
		return image;
	}

	public delegate void RowAction( Span<float> row );

	/// <summary>Runs over each row of the color channels that have texels.</summary>
	public void ForEachColor( RowAction action ) => ForEachRow( Channels.Color, action );

	public void ForEachRow( Channels channels, RowAction action )
	{
		for ( var c = 0; c < 4; c++ )
		{
			if ( ((int)channels & (1 << c)) == 0 || data[c] is not { } texels ) continue;
			Rows( Height * Depth, Width, y => action( texels.AsSpan( y * Width, Width ) ) );
		}
	}

	/// <summary>Runs <paramref name="action"/> for each of <paramref name="rows"/>, on several threads when there's enough to do.</summary>
	public static void Rows( int rows, int texelsPerRow, Action<int> action )
	{
		if ( rows < 2 || (long)rows * texelsPerRow < ParallelTexels )
		{
			for ( var y = 0; y < rows; y++ ) action( y );
			return;
		}

		var batch = Math.Max( 1, ParallelTexels / 4 / Math.Max( 1, texelsPerRow ) );
		Parallel.For( 0, (rows + batch - 1) / batch, i =>
		{
			var end = Math.Min( rows, (i + 1) * batch );
			for ( var y = i * batch; y < end; y++ ) action( y );
		} );
	}

	/// <summary>A number that changes when the image does.</summary>
	public uint Checksum()
	{
		var hash = new XxHash3();
		hash.Append( MemoryMarshal.AsBytes<int>( [Width, Height, Depth, (int)Present] ) );
		for ( var c = 0; c < 4; c++ ) hash.Append( MemoryMarshal.AsBytes<float>( data[c] ?? [constants[c]] ) );
		return (uint)hash.GetCurrentHashAsUInt64();
	}

	/// <summary>The mean of each channel.</summary>
	public Vector4 Average()
	{
		var average = new Vector4();
		for ( var c = 0; c < 4; c++ )
		{
			if ( data[c] is not { } texels )
			{
				average[c] = constants[c];
				continue;
			}
			var sum = 0.0;
			foreach ( var value in texels ) sum += value;
			average[c] = (float)(sum / texels.Length);
		}
		return average;
	}

	// Cube faces are turned with these. Each is its own inverse or undone by another.

	public FloatImage MirrorHorizontal() => Rearrange( Width, Height, ( x, y ) => (Width - 1 - x, y) );

	public FloatImage MirrorVertical() => Rearrange( Width, Height, ( x, y ) => (x, Height - 1 - y) );

	public FloatImage Rotate180() => Rearrange( Width, Height, ( x, y ) => (Width - 1 - x, Height - 1 - y) );

	public FloatImage RotateClockwise() => Rearrange( Height, Width, ( x, y ) => (y, Height - 1 - x) );

	public FloatImage RotateCounterClockwise() => Rearrange( Height, Width, ( x, y ) => (Width - 1 - y, x) );

	/// <summary>A part of a single image, which has to be inside it.</summary>
	public FloatImage Crop( int left, int top, int width, int height ) => Rearrange( width, height, ( x, y ) => (left + x, top + y) );

	FloatImage Rearrange( int width, int height, Func<int, int, (int X, int Y)> from )
	{
		var image = Like( width, height, Depth );
		for ( var c = 0; c < 4; c++ )
		{
			if ( data[c] is not { } source ) continue;
			var target = image.data[c];
			Rows( height * Depth, width, row =>
			{
				var (z, y) = Math.DivRem( row, height );
				for ( var x = 0; x < width; x++ )
				{
					var (sx, sy) = from( x, y );
					target[row * width + x] = source[Index( sx, sy, z )];
				}
			} );
		}
		return image;
	}
}
