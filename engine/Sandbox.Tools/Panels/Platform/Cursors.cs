using Sandbox.Engine;
using System;

namespace Editor;

/// <summary>
/// The cursors widgets can have. What the system has no cursor for is drawn here.
/// </summary>
internal static class Cursors
{
	/// <summary>
	/// The cursor's CSS name, or null for the arrow. One that's drawn, or a widget's own image, comes back as
	/// custom: a name only <see cref="SdlCursors"/> knows.
	/// </summary>
	public static string GetName( CursorShape shape, Pixmap image, out bool custom )
	{
		custom = false;

		var name = shape switch
		{
			CursorShape.OpenHand => Draw( "editor-open-hand", OpenHand, 8, 8 ),
			CursorShape.ClosedHand => Draw( "editor-closed-hand", ClosedHand, 8, 8 ),
			CursorShape.DragCopy => Draw( "editor-drag-copy", DragCopy, 0, 0 ),
			CursorShape.DragLink => Draw( "editor-drag-link", DragLink, 0, 0 ),
			CursorShape.BitmapCursor or CursorShape.CustomCursor => image?.GetCursorName(),
			_ => null
		};

		custom = name is not null;
		return name ?? SystemName( shape );
	}

	static string SystemName( CursorShape shape ) => shape switch
	{
		CursorShape.Cross => "crosshair",
		CursorShape.Wait => "wait",
		CursorShape.Busy => "progress",
		CursorShape.IBeam => "text",
		CursorShape.SizeV or CursorShape.SplitV => "ns-resize",
		CursorShape.SizeH or CursorShape.SplitH => "ew-resize",
		CursorShape.SizeBDiag => "nesw-resize",
		CursorShape.SizeFDiag => "nwse-resize",
		CursorShape.SizeAll => "move",
		CursorShape.Blank => "none",
		CursorShape.Finger => "pointer",
		CursorShape.Forbidden => "not-allowed",
		_ => null
	};

	/// <summary>
	/// A picture as pixels: # is black, . is white and the rest is clear.
	/// </summary>
	internal static byte[] ToPixels( string picture, out int width, out int height )
	{
		var rows = picture.Split( '\n' );
		height = rows.Length;
		width = rows.Max( x => x.Length );

		var pixels = new byte[width * height * 4];

		for ( var y = 0; y < height; y++ )
		{
			for ( var x = 0; x < rows[y].Length; x++ )
			{
				if ( rows[y][x] is not ('#' or '.') ) continue;

				var white = (byte)(rows[y][x] == '.' ? 255 : 0);
				var pixel = pixels.AsSpan( (x + y * width) * 4, 4 );
				pixel.Fill( white );
				pixel[3] = 255;
			}
		}

		return pixels;
	}

	static string Draw( string name, string picture, int hotX, int hotY )
	{
		// A game that closes takes every cursor with it
		if ( SdlCursors.HasUserCursor( name ) ) return name;

		var pixels = ToPixels( picture, out var width, out var height );
		return SdlCursors.CreateCursor( name, pixels, width, height, hotX, hotY ) ? name : null;
	}

	internal const string OpenHand = """
		      ##
		   ###..###
		  #..#..#..#
		  #..#..#..###
		   #.#..#..#..#
		   #..#.#.#..#
		 ## #.......#.#
		#..##.........#
		#...#.........#
		 #............#
		  #..........#
		   #.........#
		    #.......#
		     #......#
		     #......#
		     ########
		""";

	internal const string ClosedHand = """


		   ### ## ##
		  #..##..#..##
		  #........#..#
		   #..........#
		  ##..........#
		 #...........#
		 #...........#
		  #..........#
		   #........#
		    #.......#
		     #......#
		     #......#
		     ########
		""";

	const string Arrow = """
		#
		##
		#.#
		#..#
		#...#
		#....#
		#.....#
		#......#
		#.......#
		#........#
		#.....#####
		#..#..#
		#.# #..#
		##  #..#
		     #..#
		     #..#
		      ##
		""";

	internal const string DragCopy = Arrow + "\n" + """
		           #########
		           #.......#
		           #...#...#
		           #...#...#
		           #.#####.#
		           #...#...#
		           #...#...#
		           #.......#
		           #########
		""";

	internal const string DragLink = Arrow + "\n" + """
		           #########
		           #.......#
		           #..####.#
		           #...###.#
		           #..####.#
		           #.###.#.#
		           #.##....#
		           #.......#
		           #########
		""";
}
