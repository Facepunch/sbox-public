using System;
using System.Collections.Generic;

namespace Editor.RectEditor;

public partial class RectAssetData
{
	public class Properties
	{
		public bool AllowRotation { get; set; }
		public bool AllowTiling { get; set; }
	}

	public class Subrect
	{
		public int[] Min { get; set; }
		public int[] Max { get; set; }

		public Properties Properties { get; set; }

		internal bool IsValid => Min is { Length: >= 2 } && Max is { Length: >= 2 }
			&& Min[0] >= 0 && Min[1] >= 0 && Max[0] <= Resolution && Max[1] <= Resolution
			&& Min[0] < Max[0] && Min[1] < Max[1];

		internal Vector2 Lower => new Vector2( Min[0], Min[1] ) / Resolution;
		internal Vector2 Upper => new Vector2( Max[0], Max[1] ) / Resolution;
	}

	public class SubrectSet
	{
		public string Name { get; set; }
		public List<Subrect> Rectangles { get; set; }
	}

	public List<SubrectSet> RectangleSets { get; set; }

	internal const int Resolution = 1 << 15;
	const float Tol = 1f / 32f;

	/// <summary>
	/// A hotspot in normalized UV coordinates. If <see cref="Rotated"/> is true, rotate
	/// the island by 90 degrees before fitting it to these bounds.
	/// </summary>
	public readonly record struct SelectedRect( Vector2 Min, Vector2 Max, bool Rotated, bool Tiling )
	{
		// Only a full sheet axis can repeat. A full sheet uses U.
		public bool TileU => Tiling && Min.x == 0 && Max.x == 1;
		public bool TileV => Tiling && !TileU && Min.y == 0 && Max.y == 1;
	}

	internal IEnumerable<Subrect> Rectangles()
	{
		foreach ( var set in RectangleSets ?? [] )
		{
			foreach ( var rect in set?.Rectangles ?? [] )
			{
				if ( rect?.IsValid == true )
					yield return rect;
			}
		}
	}

	static void ComputeRectangleMatchFactors( int islandX, int islandY, int width, int height, SelectedRect rect, out float scaleFactor, out float aspectFactor )
	{
		// Tiling can extend a strip. Shorter faces still compete with fixed rectangles at their original size.
		if ( rect.TileU ) width = Math.Max( width, islandX );
		if ( rect.TileV ) height = Math.Max( height, islandY );

		var islandAspectX = MathF.Max( (float)islandX / islandY, 1f );
		var islandAspectY = MathF.Max( (float)islandY / islandX, 1f );

		var scaleX = (float)Math.Min( islandX, width ) / Math.Max( islandX, width );
		var scaleY = (float)Math.Min( islandY, height ) / Math.Max( islandY, height );
		scaleFactor = MathF.Min( scaleX, scaleY );

		var rectAspectX = MathF.Max( (float)width / height, 1f );
		var rectAspectY = MathF.Max( (float)height / width, 1f );

		var aspectX = MathF.Min( islandAspectX, rectAspectX ) / MathF.Max( islandAspectX, rectAspectX );
		var aspectY = MathF.Min( islandAspectY, rectAspectY ) / MathF.Max( islandAspectY, rectAspectY );
		aspectFactor = MathF.Min( aspectX, aspectY );
	}

	/// <summary>
	/// Finds the best matching hotspot for an island. Cycles through equally good matches
	/// using the island's current UV bounds. Returns false for invalid sizes or an empty layout.
	/// </summary>
	/// <param name="size">Island width and height in world units.</param>
	/// <param name="mappingSize">Width and height of the full texture in world units.</param>
	/// <param name="currentMin">Minimum of the island's current normalized UVs.</param>
	/// <param name="currentMax">Maximum of the island's current normalized UVs.</param>
	/// <param name="useTiling">Allow tiling on rectangles that support it.</param>
	/// <param name="result">The selected rectangle, or the default value if no match was found.</param>
	public bool TryFindSubrect( Vector2 size, Vector2 mappingSize, Vector2 currentMin, Vector2 currentMax, bool useTiling, out SelectedRect result )
	{
		result = default;
		if ( !size.IsFinite || size.x <= 0 || size.y <= 0 ) return false;
		if ( !mappingSize.IsFinite || mappingSize.x <= 0 || mappingSize.y <= 0 ) return false;

		// Match in world units. Tiny faces and narrow strips still occupy a mapping unit.
		static int Snap( float value ) => Math.Max( 1, (int)MathF.Round( value ) );
		var islandX = Snap( size.x );
		var islandY = Snap( size.y );
		var possible = new List<SelectedRect>();
		var bestScale = 0f;
		var bestAspect = 0f;

		foreach ( var rect in Rectangles() )
		{
			var min = rect.Lower;
			var max = rect.Upper;
			var candidate = new SelectedRect( min, max, false, useTiling && rect.Properties?.AllowTiling == true );
			var dimensions = (max - min) * mappingSize;
			var width = Snap( dimensions.x );
			var height = Snap( dimensions.y );
			ComputeRectangleMatchFactors( islandX, islandY, width, height, candidate, out var scale, out var aspect );
			var rotated = false;

			if ( rect.Properties?.AllowRotation == true )
			{
				ComputeRectangleMatchFactors( islandY, islandX, width, height, candidate, out var rs, out var ra );
				if ( rs > scale || (rs == scale && ra > aspect) )
				{
					rotated = true;
					scale = rs;
					aspect = ra;
				}
			}

			if ( scale < bestScale || (scale == bestScale && aspect < bestAspect) ) continue;
			if ( scale > bestScale || aspect > bestAspect )
			{
				bestScale = scale;
				bestAspect = aspect;
				possible.Clear();
			}

			possible.Add( candidate with { Rotated = rotated } );
		}

		if ( possible.Count == 0 ) return false;
		var current = FindMatchForRectangle( possible, currentMin, currentMax );
		result = possible[(current + 1) % possible.Count];
		return true;
	}

	static float FractionalDistanceSquared( float a, float b )
	{
		var delta = a - b;
		delta -= MathF.Round( delta );
		return delta * delta;
	}

	static int FindMatchForRectangle( List<SelectedRect> rects, Vector2 min, Vector2 max )
	{
		var best = -1;
		var minSum = Tol * Tol * 2f;

		for ( var i = 0; i < rects.Count; ++i )
		{
			var r = rects[i];
			// The tiled axis has a random offset and a world-scaled span.
			var sum = 0f;
			if ( !r.TileU ) sum += FractionalDistanceSquared( min.x, r.Min.x ) + FractionalDistanceSquared( max.x, r.Max.x );
			if ( !r.TileV ) sum += FractionalDistanceSquared( min.y, r.Min.y ) + FractionalDistanceSquared( max.y, r.Max.y );
			if ( sum >= minSum ) continue;

			minSum = sum;
			best = i;
		}

		return best;
	}
}
