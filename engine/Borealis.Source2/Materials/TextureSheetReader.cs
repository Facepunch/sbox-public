using Borealis.Content;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using static Borealis.Content.TextureSheet;

namespace Borealis.Source2.Materials;

/// <summary>Reads sprite sheets from Source 2 texture resources.</summary>
public static class TextureSheetReader
{
	const int ExtraDataSheet = 2;

	/// <summary>The sheet in a compiled texture's bytes, or null when it has none.</summary>
	public static TextureSheet Read( byte[] data )
	{
		if ( data is null ) return null;

		try
		{
			var resource = ResourceFile.Read( data );
			var (offset, _) = resource.Find( "DATA" );

			// VTEX_Header_t: version, flags, reflectivity, size, format, mips, picmip; then the extra data's offset and count
			var extraStart = offset + 4 + 16 + 6 + 2 + 4;
			var extraOffset = Int( data, extraStart );
			var extraCount = Int( data, extraStart + 4 );
			for ( int i = 0; i < extraCount; i++ )
			{
				var entry = extraStart + extraOffset + i * 12;
				if ( Int( data, entry ) != ExtraDataSheet ) continue;
				return ReadSheet( data, entry + 4 + Int( data, entry + 4 ) );
			}
		}
		catch ( Exception e ) when ( e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
			// Not a texture, or one cut short: no sheet
		}

		return null;
	}

	/// <summary>The sheet a texture's header read (<see cref="TextureHeader.Sheet"/>), or null when it has none.</summary>
	public static TextureSheet From( IReadOnlyList<SheetSequence> sequences )
	{
		if ( sequences is not { Count: > 0 } ) return null;

		var read = new Sequence[sequences.Count];
		for ( int s = 0; s < read.Length; s++ )
		{
			var sequence = sequences[s];
			var frames = new Frame[sequence.Frames.Count];
			for ( int f = 0; f < frames.Length; f++ )
			{
				var frame = sequence.Frames[f];
				var images = new Image[frame.Images.Count];
				for ( int i = 0; i < images.Length; i++ )
				{
					var image = frame.Images[i];
					images[i] = new Image(
						new Vector4( image.CroppedMin.X, image.CroppedMin.Y, image.CroppedMax.X, image.CroppedMax.Y ),
						new Vector4( image.UncroppedMin.X, image.UncroppedMin.Y, image.UncroppedMax.X, image.UncroppedMax.Y ) );
				}

				frames[f] = new Frame( frame.DisplayTime, images );
			}

			read[s] = new Sequence( (int)sequence.Id, sequence.Clamp, sequence.AlphaCrop, sequence.TotalTime, frames );
		}

		return new TextureSheet( read );
	}

	// Offsets in the sheet are relative to where they're stored
	static TextureSheet ReadSheet( byte[] data, int at )
	{
		var count = Int( data, at + 4 );
		var sequences = new Sequence[count];
		var position = at + 8;
		for ( int s = 0; s < count; s++, position += 32 )
		{
			var id = Int( data, position );
			var clamp = data[position + 4] != 0;
			var alphaCrop = data[position + 5] != 0;
			var framesAt = position + 8 + Int( data, position + 8 );
			var frameCount = Int( data, position + 12 );
			var totalTime = Float( data, position + 16 );

			var frames = new Frame[frameCount];
			for ( int f = 0; f < frameCount; f++ )
			{
				var frame = framesAt + f * 12;
				var imagesAt = frame + 4 + Int( data, frame + 4 );
				var images = new Image[Int( data, frame + 8 )];
				for ( int i = 0; i < images.Length; i++ )
				{
					var image = imagesAt + i * 32;
					images[i] = new Image(
						new Vector4( Float( data, image ), Float( data, image + 4 ), Float( data, image + 8 ), Float( data, image + 12 ) ),
						new Vector4( Float( data, image + 16 ), Float( data, image + 20 ), Float( data, image + 24 ), Float( data, image + 28 ) ) );
				}

				frames[f] = new Frame( Float( data, frame ), images );
			}

			sequences[s] = new Sequence( id, clamp, alphaCrop, totalTime, frames );
		}

		return new TextureSheet( sequences );
	}

	static int Int( byte[] data, int at ) => BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( at, 4 ) );
	static float Float( byte[] data, int at ) => BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( at, 4 ) );
}
