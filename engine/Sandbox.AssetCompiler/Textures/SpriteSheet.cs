using System.Numerics;
using System.Text.Json;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Textures;

using Vector2 = System.Numerics.Vector2;

/// <summary>
/// Pictures packed into one texture, in sequences that particles and decals play or pick from. A sequence is one picture, or
/// a flip book of equal frames cut from it.
/// </summary>
sealed class SpriteSheet
{
	public const string VersionName = "GenerateSheetData";

	public const uint Version = 6;

	const int LargestSide = 8192, SmallestSide = 64;

	/// <param name="Hidden">The most alpha a texel can have that can't be seen.</param>
	sealed record Frame( FloatImage Image, float Hidden )
	{
		public int X { get; set; }
		public int Y { get; set; }
	}

	sealed record Sequence( string Name, bool Clamp, List<Frame> Frames );

	readonly List<Sequence> sequences = [];

	public FloatImage Image { get; private set; }

	public int Sequences => sequences.Count;

	public int Animations => sequences.Count( x => x.Frames.Count > 1 );

	/// <param name="space">How the pictures' colors are stored.</param>
	public static SpriteSheet Build( CompileContext context, JsonElement description, ColorSpace space )
	{
		var sheet = new SpriteSheet();
		(string Name, FloatImage Image, float Hidden) last = default;
		foreach ( var item in description.EnumerateArray() )
		{
			if ( item.ValueKind != JsonValueKind.Object || !item.TryGetProperty( "Source", out var source ) || source.GetString() is not { Length: > 0 } name ) continue;

			if ( last.Name != name )
			{
				// A picture that's missing only leaves a gap, which it fills when it turns up
				var data = context.ReadInput( name, optional: context.Resolve( name ) is null );
				if ( data is null )
				{
					context.Warning( $"Can't find {name}, so the sheet doesn't have it" );
					continue;
				}
				var file = Textures.Image.ReadFile( context, name, data );

				// Less than a step of 8 bits is only in 16-bit pictures by accident
				last = (name, file.ToLinear( ColorSpace.Linear ), file.Bits == 16 ? 255 / 65535f : 0);
			}

			int Number( string key ) => item.TryGetProperty( key, out var value ) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
			bool Flag( string key ) => item.TryGetProperty( key, out var value ) && value.ValueKind == JsonValueKind.True;

			var (columns, rows) = (Number( "Columns" ), Number( "Rows" ));
			var sequence = new Sequence( name, !Flag( "IsLooping" ), [] );
			if ( Flag( "FlipBook" ) && columns > 0 && rows > 0 )
			{
				var width = last.Image.Width / columns;
				var height = last.Image.Height / rows;
				if ( width == 0 || height == 0 ) throw new CompileException( $"{name} is too small to have {columns}x{rows} frames" );
				var count = Number( "Frames" );
				count = count > 0 ? Math.Min( count, columns * rows ) : columns * rows;
				for ( var i = 0; i < count; i++ ) sequence.Frames.Add( new( last.Image.Crop( i % columns * width, i / columns * height, width, height ), last.Hidden ) );
			}
			else
			{
				sequence.Frames.Add( new( last.Image, last.Hidden ) );
			}
			sheet.sequences.Add( sequence );
		}

		// With none of them it's an empty texture, so that what uses it still loads
		sheet.Pack();
		ColorSpaces.ToLinear( sheet.Image, space );
		return sheet;
	}

	/// <summary>Packs every frame into the smallest square they fit, then cuts off what they leave of it.</summary>
	void Pack()
	{
		var frames = sequences.SelectMany( x => x.Frames ).ToList();
		(int Width, int Height) used = default;
		var best = 0;
		for ( var side = LargestSide; side >= SmallestSide && TryPack( frames, side, out var size ); side /= 2 ) (best, used) = (side, size);
		if ( best == 0 ) throw new CompileException( $"The sheet's {frames.Count} frames don't fit in {LargestSide}x{LargestSide}" );
		TryPack( frames, best, out used );

		Image = new FloatImage( (int)BitOperations.RoundUpToPowerOf2( (uint)used.Width ), (int)BitOperations.RoundUpToPowerOf2( (uint)used.Height ) );
		for ( var c = 0; c < 4; c++ ) Image.Require( c ).AsSpan().Clear();
		foreach ( var frame in frames )
		{
			for ( var c = 0; c < 4; c++ )
			{
				for ( var y = 0; y < frame.Image.Height; y++ )
				{
					var to = Image.Row( c, frame.Y + y ).Slice( frame.X, frame.Image.Width );
					if ( frame.Image.Has( c ) ) frame.Image.Row( c, y ).CopyTo( to );
					else to.Fill( frame.Image.Constant( c ) );
				}
			}
		}
	}

	record struct Area( int X, int Y, int Width, int Height, bool Filled = false );

	/// <summary>Puts each frame in the free area it leaves least of, whose rest becomes one or two free areas.</summary>
	static bool TryPack( List<Frame> frames, int side, out (int Width, int Height) used )
	{
		used = (1, 1);
		var areas = new List<Area> { new( 0, 0, side, side ) };
		foreach ( var frame in frames )
		{
			var (width, height) = (frame.Image.Width, frame.Image.Height);
			var best = -1;
			var least = long.MaxValue;
			for ( var i = 0; i < areas.Count; i++ )
			{
				var area = areas[i];
				if ( area.Filled || area.Width < width || area.Height < height ) continue;
				var rest = (long)area.Width * area.Height - (long)width * height;
				if ( rest >= least ) continue;
				(best, least) = (i, rest);
				if ( rest == 0 ) break;
			}
			if ( best < 0 ) return false;

			var place = areas[best];
			areas[best] = new( place.X, place.Y, width, height, true );
			var wide = width > height;
			var beside = new Area( place.X + width, place.Y, place.Width - width, place.Height == height || wide ? height : place.Height );
			var below = new Area( place.X, place.Y + height, place.Width == width || wide ? place.Width : width, place.Height - height );
			if ( wide )
			{
				if ( beside.Width > 0 ) areas.Insert( best + 1, beside );
				if ( below.Height > 0 ) areas.Insert( best + 1, below );
			}
			else
			{
				if ( below.Height > 0 ) areas.Insert( best + 1, below );
				if ( beside.Width > 0 ) areas.Insert( best + 1, beside );
			}

			(frame.X, frame.Y) = (place.X, place.Y);
			used = (Math.Max( used.Width, place.X + width ), Math.Max( used.Height, place.Y + height ));
		}
		return true;
	}

	/// <summary>The sheet as the engine reads it: which part of the texture each frame is.</summary>
	public byte[] Write()
	{
		var stream = new ResourceStream();
		var root = stream.Allocate( 8 );
		var list = stream.Allocate( sequences.Count * 32, 4 );
		stream.SetArray( root, list, sequences.Count );
		for ( var s = 0; s < sequences.Count; s++ )
		{
			var sequence = sequences[s];
			var at = list + s * 32;
			stream.Set( at, s );
			stream.Set( at + 4, sequence.Clamp );

			// One that stops at its last frame gets there as that starts, so it doesn't add to how long it takes
			var last = sequence.Clamp && sequence.Frames.Count > 1 ? sequence.Frames.Count - 1 : -1;
			stream.Set( at + 16, (float)(sequence.Frames.Count - (last < 0 ? 0 : 1)) );
			stream.SetString( at + 20, sequence.Name );

			var frames = stream.Allocate( sequence.Frames.Count * 12, 4 );
			stream.SetArray( at + 8, frames, sequence.Frames.Count );
			for ( var f = 0; f < sequence.Frames.Count; f++ )
			{
				var frame = sequence.Frames[f];
				var images = stream.Allocate( 32, 4 );
				stream.Set( frames + f * 12, f == last ? 0f : 1f );
				stream.SetArray( frames + f * 12 + 4, images, 1 );

				// Half a texel in from the edges, so sampling doesn't reach the next frame
				Vector2 At( int x, int y ) => new( (frame.X + x + 0.5f) / Image.Width, (frame.Y + y + 0.5f) / Image.Height );
				var (left, top, right, bottom) = Visible( frame.Image, frame.Hidden );
				var start = At( left, top );
				var end = At( right, bottom );
				stream.Set( images, start );
				stream.Set( images + 8, start.X > end.X || start.Y > end.Y ? start : end );
				stream.Set( images + 16, At( 0, 0 ) );
				stream.Set( images + 24, At( frame.Image.Width - 1, frame.Image.Height - 1 ) );
			}
		}
		return stream.ToArray();
	}

	/// <summary>The part of a frame that isn't see-through, or a line down its middle if it all is.</summary>
	static (int Left, int Top, int Right, int Bottom) Visible( FloatImage image, float hidden )
	{
		// Sharpened pictures can have less than none, which counts as seen
		bool Empty( int x, int y ) => image[3, image.Index( x, y )] is >= 0 and var alpha && alpha <= hidden;
		bool EmptyColumn( int x )
		{
			for ( var y = 0; y < image.Height; y++ ) if ( !Empty( x, y ) ) return false;
			return true;
		}

		var (width, height) = (image.Width, image.Height);
		var left = 0;
		while ( left < width && EmptyColumn( left ) ) left++;
		var right = 0;
		while ( right < width - left && EmptyColumn( width - 1 - right ) ) right++;

		bool EmptyRow( int y )
		{
			for ( var x = left; x < width - right; x++ ) if ( !Empty( x, y ) ) return false;
			return true;
		}
		var top = 0;
		while ( top < height && EmptyRow( top ) ) top++;
		var bottom = 0;
		while ( bottom < height - top && EmptyRow( height - 1 - bottom ) ) bottom++;

		if ( right == 0 && left == width ) (left, right) = (width - width / 2, width / 2);
		if ( bottom == 0 && top == height ) (top, bottom) = (height - height / 2, height / 2);
		return (left, top, width - 1 - right, height - 1 - bottom);
	}
}
