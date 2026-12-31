using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Trades a little of what blocks look like for how small they compress, by how much of that a kind of texture can take.
/// What's smooth, exactly clear or solid, or a normal that bends light evenly is kept closest.
/// </summary>
sealed class RateDistortion
{
	/// <summary>How much a saved bit is worth in each kind of texture.</summary>
	const float Strength = 1, NormalStrength = 0.35f, AlphaStrength = 0.75f;

	/// <summary>Blocks are changed in groups of this many, each on its own.</summary>
	const int Group = 512;

	/// <summary>What varies less than this in a block is smooth.</summary>
	const float SmoothDeviation = 2.9f;

	const float SmoothScale = 120;

	readonly TextureFormat format;
	readonly float strength;
	readonly bool isNormal, isPackedNormal;

	RateDistortion( TextureFormat format, float strength, bool isNormal, bool isPackedNormal )
	{
		this.format = format;
		this.strength = strength;
		this.isNormal = isNormal;
		this.isPackedNormal = isPackedNormal;
	}

	/// <summary>What to do to a texture's mips, or null when they should stay as they were encoded.</summary>
	public static RateDistortion Choose( TextureSettings settings, TextureFormat format, List<List<FloatImage>[]> frames, int mipCount )
	{
		if ( format is not (TextureFormat.Dxt1 or TextureFormat.Dxt5 or TextureFormat.Ati1 or TextureFormat.Ati2 or TextureFormat.Bc7) ) return null;
		if ( !settings.Channels.Exists( HasNormals ) ) return new( format, Strength, false, false );

		// Only when it's clear which channels have the normal, so that where it's smooth can be seen
		var pair = NormalChannels( settings );
		if ( pair is null || format != TextureFormat.Bc7 && !(format == TextureFormat.Ati2 && pair is (0, 1 ) or (1, 0 )) ) return null;
		foreach ( var mip in frames.SelectMany( x => x ).SelectMany( x => x.Take( mipCount ) ) )
		{
			if ( mip.Depth > 1 || format.Bytes( mip.Width, mip.Height ) <= TextureResource.LeastSaving ) continue;
			if ( !HasSmoothPatch( PixelWriter.ToRgba8( mip ), mip.Width, mip.Height, pair.Value ) ) continue;

			// Those with roughness in blue can still be changed as long as smooth normals keep their shape
			var channel = settings.Channels[0];
			if ( format == TextureFormat.Bc7 && channel.Mips.Algorithm == "HemiOctIsoRoughness_RG_B" && channel is { From: "rgba", To: "rgba" } ) return new( format, NormalStrength, true, true );
			return null;
		}
		return new( format, NormalStrength, true, false );
	}

	static bool HasNormals( TextureOutputChannel channel )
	{
		var algorithm = channel.Mips.Algorithm;
		if ( algorithm.StartsWith( "HemiOct", StringComparison.OrdinalIgnoreCase ) || algorithm.Contains( "Normal", StringComparison.OrdinalIgnoreCase ) ) return true;

		// That one only uses normals to work out roughness
		return algorithm != "AnisoRoughness_RG" && channel.Inputs.Any( x => x.Contains( "Normal", StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>The two channels of the texture a normal is packed in.</summary>
	static (int, int)? NormalChannels( TextureSettings settings )
	{
		if ( settings.Channels.Count != 1 ) return null;
		var channel = settings.Channels[0];
		var packed = channel.Mips.Algorithm switch
		{
			"HemiOctIsoRoughness_RG_B" or "HemiOctAnisoRoughness_RG_BA" => "rg",
			"HemiOctNormal" or "HemiOctAnisoRoughness" => "ga",
			_ => null,
		};
		if ( packed is null || channel.To.Distinct().Count() != channel.To.Length ) return null;
		var one = channel.From.IndexOf( packed[0] );
		var other = channel.From.IndexOf( packed[1] );
		if ( one < 0 || other < 0 || one >= channel.To.Length || other >= channel.To.Length ) return null;
		return ("rgba".IndexOf( channel.To[one] ), "rgba".IndexOf( channel.To[other] ));
	}

	/// <summary>Whether four blocks next to each other are all smooth.</summary>
	static bool HasSmoothPatch( byte[] texels, int width, int height, (int One, int Other) channels )
	{
		var blocks = Blocks( texels, width, height );
		var (across, down) = ((width + 3) / 4, (height + 3) / 4);
		var smooth = new bool[across * down];
		FloatImage.Rows( down, across * 16, y =>
		{
			for ( var x = y * across; x < (y + 1) * across; x++ )
			{
				var block = blocks.AsSpan( x * 16, 16 );
				smooth[x] = EntropyReducer.Spread( block, channels.One ) < 2153 && EntropyReducer.Spread( block, channels.Other ) < 2153;
			}
		} );
		for ( var y = 1; y < down; y++ )
		{
			for ( var x = y * across + 1; x < (y + 1) * across; x++ )
			{
				if ( smooth[x] && smooth[x - 1] && smooth[x - across] && smooth[x - across - 1] ) return true;
			}
		}
		return false;
	}

	/// <summary>An image's texels a block at a time. Past an edge the last texel is repeated, as encoders do.</summary>
	static uint[] Blocks( byte[] texels, int width, int height )
	{
		var (across, down) = ((width + 3) / 4, (height + 3) / 4);
		var blocks = new uint[across * down * 16];
		FloatImage.Rows( down, across * 16, blockY =>
		{
			var from = MemoryMarshal.Cast<byte, uint>( texels );
			for ( var i = 0; i < 16; i++ )
			{
				var line = from.Slice( Math.Min( blockY * 4 + (i >> 2), height - 1 ) * width, width );
				for ( var x = 0; x < across; x++ ) blocks[(blockY * across + x) * 16 + i] = line[Math.Min( x * 4 + (i & 3), width - 1 )];
			}
		} );
		return blocks;
	}

	/// <summary>Changes an image's encoded blocks in place.</summary>
	/// <param name="srgb">Its channels are a color.</param>
	public void Apply( byte[] encoded, FloatImage image, bool srgb )
	{
		var (across, down) = ((image.Width + 3) / 4, (image.Height + 3) / 4);
		var source = Blocks( PixelWriter.ToRgba8( image ), image.Width, image.Height );
		var hasAlpha = false;
		if ( format is TextureFormat.Dxt5 or TextureFormat.Bc7 ) foreach ( var texel in source ) hasAlpha |= texel < 0xFF000000;
		if ( isPackedNormal && hasAlpha ) return;

		var alphaStrength = !hasAlpha ? strength : isNormal ? Math.Min( strength, AlphaStrength ) : AlphaStrength;
		var isColor = srgb && !isNormal && !hasAlpha && format == TextureFormat.Bc7;
		var color = new EntropyReducer.Settings
		{
			Stride = format.UnitBytes,
			Offset = format == TextureFormat.Dxt5 ? 8 : 0,
			Strength = strength,
			SmoothScale = float.Lerp( 15, 50, Math.Min( 1, strength / 8 ) ),
			KeepsExact = hasAlpha || isPackedNormal,
		};
		var channel = new EntropyReducer.Settings
		{
			Stride = format.UnitBytes,
			Last = 1,
			Strength = alphaStrength,
			SmoothScale = float.Lerp( 10, 30, Math.Min( 1, alphaStrength / 4 ) ),
			KeepsExact = hasAlpha,
			KeepsAlphaEnds = hasAlpha,
			MostRmsRatio = hasAlpha ? 1.05f : 10,
		};
		switch ( format )
		{
			case TextureFormat.Dxt1:
				Run<Bc1>( encoded, source, SmoothRegions( source, across, down, strength, color.SmoothScale ), color );
				break;
			case TextureFormat.Dxt5:
				var alpha = channel with { First = 3, Last = 4 };
				Run<Bc3Alpha>( encoded, source, hasAlpha ? WithSmoothAlpha( source, [], alpha ) : [], alpha );
				Run<Bc3Color>( encoded, source, SmoothRegions( source, across, down, strength, color.SmoothScale ), color );
				break;
			case TextureFormat.Ati1:
				Run<Bc4>( encoded, source, [], channel );
				break;
			case TextureFormat.Ati2:
				Run<Bc4>( encoded, source, [], channel );
				Run<Bc5Green>( encoded, source, [], channel with { Offset = 8, First = 1, Last = 2 } );
				break;
			case TextureFormat.Bc7:
				var all = color with
				{
					Size = 16,
					Last = 4,
					Strength = alphaStrength,
					AlphaWeight = hasAlpha ? 4 : 1,
					SmoothScale = float.Lerp( 15, 50, Math.Min( 1, alphaStrength / 4 ) ),
					RefitsColors = isColor,
					ShortestMatch = isColor ? 4 : 3,
					LeastError = isPackedNormal ? 0 : 1,
					MostRmsRatio = hasAlpha ? 1.05f : 10,
					KeepsAlphaEnds = hasAlpha,
					Metric = isPackedNormal ? EntropyReducer.Metric.Normal : isColor ? EntropyReducer.Metric.Color : EntropyReducer.Metric.Plain,
				};
				var scales = SmoothRegions( source, across, down, alphaStrength, all.SmoothScale );
				Run<Bc7>( encoded, source, hasAlpha ? WithSmoothAlpha( source, scales, all ) : scales, all );
				break;
		}
	}

	static void Run<T>( byte[] encoded, uint[] source, float[] scales, EntropyReducer.Settings settings ) where T : EntropyReducer.IDecoder
	{
		var blocks = source.Length / 16;
		var groups = Math.Max( 1, blocks / Group );
		Parallel.For( 0, groups, i =>
		{
			var first = (int)((long)blocks * i / groups);
			var last = (int)((long)blocks * (i + 1) / groups);
			EntropyReducer.Reduce<T>( encoded.AsSpan( first * settings.Stride, (last - first) * settings.Stride ), source.AsSpan( first * 16, (last - first) * 16 ),
				scales.Length == 0 ? [] : scales.AsSpan( first, last - first ), settings );
		} );
	}

	/// <summary>
	/// How much more errors count in blocks that are part of a large smooth region, where they'd make bands. Others have -1.
	/// </summary>
	static float[] SmoothRegions( uint[] source, int across, int down, float strength, float least )
	{
		const int SmallestRegion = 64;
		var isRough = new bool[across * down];
		FloatImage.Rows( down, across * 16, y =>
		{
			for ( var x = y * across; x < (y + 1) * across; x++ ) isRough[x] = IsRough( source.AsSpan( x * 16, 16 ) );
		} );

		int Rough( bool[] mask, int x, int y )
		{
			var count = 0;
			for ( var dy = -1; dy <= 1; dy++ )
			{
				for ( var dx = -1; dx <= 1; dx++ )
				{
					if ( mask[Math.Clamp( x + dx, 0, across - 1 ) + Math.Clamp( y + dy, 0, down - 1 ) * across] ) count++;
				}
			}
			return count;
		}

		// Rough blocks take the ones around them with them, and then smooth ones that have more rough ones around them than not
		var next = new bool[across * down];
		for ( var pass = 0; pass < 33; pass++ )
		{
			var enough = pass == 0 ? 1 : 5;
			var (from, to) = (isRough, next);
			FloatImage.Rows( down, across * 9, y =>
			{
				for ( var x = 0; x < across; x++ ) to[y * across + x] = pass > 0 && from[y * across + x] || Rough( from, x, y ) >= enough;
			} );
			var isSame = pass > 0 && from.AsSpan().SequenceEqual( to );
			(isRough, next) = (next, isRough);
			if ( isSame ) break;
		}

		var scales = new float[across * down];
		Array.Fill( scales, -1 );
		var scale = Math.Max( least, SmoothScale * Math.Min( strength, 3 ) );
		var region = new List<int>();
		for ( var start = 0; start < isRough.Length; start++ )
		{
			if ( isRough[start] ) continue;
			region.Clear();
			region.Add( start );
			isRough[start] = true;
			for ( var i = 0; i < region.Count; i++ )
			{
				var (y, x) = Math.DivRem( region[i], across );
				if ( x > 0 ) Visit( region[i] - 1 );
				if ( x < across - 1 ) Visit( region[i] + 1 );
				if ( y > 0 ) Visit( region[i] - across );
				if ( y < down - 1 ) Visit( region[i] + across );
			}
			if ( region.Count >= SmallestRegion ) foreach ( var block in region ) scales[block] = scale;
		}
		return scales;

		void Visit( int block )
		{
			if ( isRough[block] ) return;
			isRough[block] = true;
			region.Add( block );
		}
	}

	/// <summary>Whether bands wouldn't show in a block: it varies, or is too dark or bright for them.</summary>
	static bool IsRough( ReadOnlySpan<uint> block )
	{
		var spread = Math.Max( EntropyReducer.Spread( block, 0 ), Math.Max( EntropyReducer.Spread( block, 1 ), EntropyReducer.Spread( block, 2 ) ) );
		var amount = Math.Min( 1, MathF.Sqrt( spread ) / 16 / SmoothDeviation );
		if ( amount * amount * 255 + 0.5f >= 255 ) return true;
		var luma = 0f;
		foreach ( var texel in block ) luma += (13938 * (texel & 255) + 46869 * (texel >> 8 & 255) + 4729 * (texel >> 16 & 255) + 32768 >> 16) / 16f;
		return luma is < 13 or >= 222;
	}

	/// <summary>Errors count more in blocks with smooth alpha as well, which shows on whatever is behind.</summary>
	static float[] WithSmoothAlpha( uint[] source, float[] scales, EntropyReducer.Settings settings )
	{
		if ( scales.Length == 0 )
		{
			scales = new float[source.Length / 16];
			Array.Fill( scales, -1 );
		}
		for ( var i = 0; i < scales.Length; i++ )
		{
			var block = source.AsSpan( i * 16, 16 );
			var amount = Math.Min( 1, MathF.Sqrt( EntropyReducer.Spread( block, 3 ) ) / 16 / SmoothDeviation );
			scales[i] = Math.Max( scales[i], Math.Max( EntropyReducer.SmoothScale( block, settings ), float.Lerp( SmoothScale, 1, amount * amount ) ) );
		}
		return scales;
	}

	readonly struct Bc1 : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc1( block.AsUInt64()[0], texels, true );
	}

	readonly struct Bc3Color : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc1( block.AsUInt64()[0], texels, false );
	}

	readonly struct Bc3Alpha : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc4( block.AsUInt64()[0], texels, 3 );
	}

	readonly struct Bc4 : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc4( block.AsUInt64()[0], texels, 0 );
	}

	readonly struct Bc5Green : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc4( block.AsUInt64()[0], texels, 1 );
	}

	readonly struct Bc7 : EntropyReducer.IDecoder
	{
		public static void Decode( Vector128<byte> block, Span<uint> texels ) => BlockDecoder.Bc7( block.AsUInt64()[0], block.AsUInt64()[1], texels );
	}
}
