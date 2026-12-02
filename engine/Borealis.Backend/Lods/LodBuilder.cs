using Borealis.Backend.Meshlets;
using V3 = System.Numerics.Vector3;

namespace Borealis.Backend.Lods;

/// <summary>
/// Each level targets <see cref="Ratio"/> of the previous triangle count and must stay within <see cref="KeepRatio"/>
/// to be retained. Permissive simplification allows collapses across attribute seams while still weighing attribute
/// error.
/// </summary>
internal readonly record struct LodConfig( int MaxLevels = 6, float Ratio = 0.5f, float KeepRatio = 0.8f, int MinTriangles = 16, int MinRangeTriangles = 64, float NormalWeight = 0.02f, float ColorWeight = 0.05f, bool Permissive = false )
{
	/// <summary>Normal and colour weights express attribute error as a fraction of the range's size.</summary>
	public static LodConfig Default => new( 6, 0.5f, 0.8f, 16, 64, 0.02f, 0.05f );

	public override string ToString() => FormattableString.Invariant( $"{MaxLevels} levels at {Ratio}, kept under {KeepRatio}, from {MinRangeTriangles} triangles{(Permissive ? ", permissive" : "")}" );
}

/// <summary>Coarser index ranges reuse the original vertices. Errors are expressed as a fraction of the bounds' half diagonal.</summary>
internal sealed class LodChain
{
	public uint[][] Levels { get; init; }
	public float[] Errors { get; init; }
}

/// <summary>
/// Simplifies each level from the previous one with meshoptimizer. Texture-coordinate weights account for how far the
/// mapped surface slides.
/// </summary>
internal static unsafe class LodBuilder
{
	/// <summary>
	/// Rotate triangles without changing winding, then sort them. This gives the order-sensitive simplifier the same input
	/// before and after meshlet reordering and index encoding.
	/// </summary>
	static void Canonical( ReadOnlySpan<uint> indices, Span<uint> sorted, ScratchPools scratch )
	{
		var count = indices.Length / 3;
		var triangleArray = scratch.Rent<(uint A, uint B, uint C)>( count );
		try
		{
			var triangles = triangleArray.AsSpan( 0, count );
			for ( int t = 0; t < count; t++ )
			{
				var (a, b, c) = (indices[t * 3], indices[t * 3 + 1], indices[t * 3 + 2]);
				var best = (a, b, c);
				if ( (b, c, a).CompareTo( best ) < 0 ) best = (b, c, a);
				if ( (c, a, b).CompareTo( best ) < 0 ) best = (c, a, b);
				triangles[t] = best;
			}

			triangles.Sort();
			for ( int t = 0; t < count; t++ ) (sorted[t * 3], sorted[t * 3 + 1], sorted[t * 3 + 2]) = triangles[t];
		}
		finally
		{
			scratch.Return( triangleArray );
		}
	}

	/// <summary>
	/// The levels of <paramref name="indices"/> (index values as stored, vertex <c>baseVertex + index</c> at
	/// <paramref name="position"/>), or null when it's too small, nothing simplifies or the library isn't there.
	/// </summary>
	public static LodChain Build( ReadOnlySpan<uint> indices, Func<int, V3> position, int baseVertex, LodConfig config, Func<int, System.Numerics.Vector2>[] coordinates = null, Func<int, V3> normal = null, Func<int, System.Numerics.Vector4>[] colors = null, ScratchPools scratch = null )
	{
		// meshoptimizer is built with assertions disabled.
		if ( indices.Length % 3 != 0 ) throw new ArgumentException( "Not whole triangles", nameof( indices ) );
		if ( config.MaxLevels is < 1 or > LodStore.MaxLevels ) throw new ArgumentOutOfRangeException( nameof( config ), config, $"1 to {LodStore.MaxLevels} levels" );
		var count = indices.Length;
		if ( count / 3 < Math.Max( config.MinRangeTriangles, 1 ) || !MeshOptimizer.Available ) return null;
		scratch ??= ScratchPools.Shared;
		var canonical = scratch.Rent<uint>( count );
		try
		{
			Canonical( indices, canonical.AsSpan( 0, count ), scratch );
			return BuildCanonical( canonical.AsSpan( 0, count ), position, baseVertex, config, coordinates, normal, colors, scratch );
		}
		finally
		{
			scratch.Return( canonical );
		}
	}

	static LodChain BuildCanonical( ReadOnlySpan<uint> indices, Func<int, V3> position, int baseVertex, LodConfig config, Func<int, System.Numerics.Vector2>[] coordinates, Func<int, V3> normal, Func<int, System.Numerics.Vector4>[] colors, ScratchPools scratch )
	{
		var count = indices.Length;

		uint min = uint.MaxValue, max = 0;
		for ( int k = 0; k < count; k++ )
		{
			min = Math.Min( min, indices[k] );
			max = Math.Max( max, indices[k] );
		}

		var vertexCount = (int)(max - min + 1);
		var sets = coordinates?.Length ?? 0;
		var normals = normal is not null && config.NormalWeight > 0 ? 3 : 0;
		var colorSets = config.ColorWeight > 0 ? colors?.Length ?? 0 : 0;
		var stride = sets * 2 + normals + colorSets * 4;
		var positions = scratch.Rent<V3>( vertexCount );
		var current = scratch.Rent<uint>( count );
		var destination = scratch.Rent<uint>( count );
		var attributes = scratch.Rent<float>( Math.Max( vertexCount * stride, 1 ) );
		try
		{
			return Build( indices, position, baseVertex, config, coordinates, normal, colors, min, vertexCount, sets, normals, colorSets, stride, positions, current, destination, attributes );
		}
		finally
		{
			scratch.Return( positions );
			scratch.Return( current );
			scratch.Return( destination );
			scratch.Return( attributes );
		}
	}

	static LodChain Build( ReadOnlySpan<uint> indices, Func<int, V3> position, int baseVertex, LodConfig config, Func<int, System.Numerics.Vector2>[] coordinates, Func<int, V3> normal, Func<int, System.Numerics.Vector4>[] colors,
		uint min, int vertexCount, int sets, int normals, int colorSets, int stride, V3[] positions, uint[] current, uint[] destination, float[] attributes )
	{
		var count = indices.Length;
		for ( int v = 0; v < vertexCount; v++ ) positions[v] = position( baseVertex + (int)min + v );

		// Normalize error to the bounds' half diagonal so culling can scale it by the fragment's world bounds.
		var lo = new V3( float.MaxValue );
		var hi = new V3( float.MinValue );
		for ( int k = 0; k < count; k++ )
		{
			current[k] = indices[k] - min;
			var p = positions[current[k]];
			lo = V3.Min( lo, p );
			hi = V3.Max( hi, p );
		}

		var radius = ((hi - lo) * 0.5f).Length();
		if ( !(radius > 0) || !float.IsFinite( radius ) ) return null;

		// Convert UV error to surface distance using the ratio of world and mapped areas, then normalize by meshoptimizer's
		// scale.
		Span<float> weights = stackalloc float[Math.Max( stride, 1 )];
		float extent;
		fixed ( V3* p = positions ) extent = MeshOptimizer.SimplifyScale( (float*)p, (nuint)vertexCount, 12 );
		for ( int c = 0; c < sets; c++ )
		{
			for ( int v = 0; v < vertexCount; v++ )
			{
				var uv = coordinates[c]( baseVertex + (int)min + v );
				attributes[v * stride + c * 2] = float.IsFinite( uv.X ) ? uv.X : 0;
				attributes[v * stride + c * 2 + 1] = float.IsFinite( uv.Y ) ? uv.Y : 0;
			}

			double world = 0, mapped = 0;
			for ( int t = 0; t < count; t += 3 )
			{
				var (a, b, d) = (current[t], current[t + 1], current[t + 2]);
				world += V3.Cross( positions[b] - positions[a], positions[d] - positions[a] ).Length() * 0.5;
				var ua = new System.Numerics.Vector2( attributes[a * stride + c * 2], attributes[a * stride + c * 2 + 1] );
				var ub = new System.Numerics.Vector2( attributes[b * stride + c * 2], attributes[b * stride + c * 2 + 1] ) - ua;
				var ud = new System.Numerics.Vector2( attributes[d * stride + c * 2], attributes[d * stride + c * 2 + 1] ) - ua;
				mapped += Math.Abs( ub.X * ud.Y - ub.Y * ud.X ) * 0.5;
			}

			var weight = mapped > 0 && extent > 0 ? (float)(Math.Sqrt( world / mapped ) / extent) : 0;
			weights[c * 2] = weights[c * 2 + 1] = float.IsFinite( weight ) ? weight : 0;
		}

		// meshoptimizer scales positions to the mesh extent, so normal weights are already in the required units.
		for ( int v = 0; v < vertexCount && normals > 0; v++ )
		{
			var n = normal( baseVertex + (int)min + v );
			attributes[v * stride + sets * 2] = float.IsFinite( n.X ) ? n.X : 0;
			attributes[v * stride + sets * 2 + 1] = float.IsFinite( n.Y ) ? n.Y : 0;
			attributes[v * stride + sets * 2 + 2] = float.IsFinite( n.Z ) ? n.Z : 0;
		}

		for ( int k = 0; k < normals; k++ ) weights[sets * 2 + k] = config.NormalWeight;

		for ( int c = 0; c < colorSets; c++ )
		{
			var at = sets * 2 + normals + c * 4;
			for ( int v = 0; v < vertexCount; v++ )
			{
				var color = colors[c]( baseVertex + (int)min + v );
				attributes[v * stride + at] = color.X;
				attributes[v * stride + at + 1] = color.Y;
				attributes[v * stride + at + 2] = color.Z;
				attributes[v * stride + at + 3] = color.W;
			}

			for ( int k = 0; k < 4; k++ ) weights[at + k] = config.ColorWeight;
		}

		var levels = new List<uint[]>();
		var errors = new List<float>();
		var currentLength = count;
		float total = 0;
		// Locking borders prevents most open map fragments from simplifying.
		var options = MeshOptimizer.SimplifyOptions.ErrorAbsolute | (config.Permissive ? MeshOptimizer.SimplifyOptions.Permissive : 0);
		while ( levels.Count < config.MaxLevels && currentLength / 3 > config.MinTriangles )
		{
			var target = (nuint)Math.Min( Math.Max( (int)(currentLength / 3 * config.Ratio), config.MinTriangles ) * 3, currentLength );
			float error = 0;
			nuint written;
			fixed ( uint* dst = destination )
			fixed ( uint* src = current )
			fixed ( V3* p = positions )
			fixed ( float* a = attributes )
			fixed ( float* w = weights )
			{
				written = stride > 0
					? MeshOptimizer.SimplifyWithAttributes( dst, src, (nuint)currentLength, (float*)p, (nuint)vertexCount, 12, a, (nuint)(stride * 4), w, (nuint)stride, null, target, float.MaxValue, options, &error )
					: MeshOptimizer.Simplify( dst, src, (nuint)currentLength, (float*)p, (nuint)vertexCount, 12, target, float.MaxValue, options, &error );
			}

			if ( written < 3 || written > (nuint)(currentLength * config.KeepRatio) || !float.IsFinite( error ) ) break;

			// Summing step errors bounds the deviation from the original surface.
			total += error;
			(current, destination) = (destination, current);
			currentLength = (int)written;
			var level = new uint[currentLength];
			for ( int k = 0; k < level.Length; k++ ) level[k] = current[k] + min;
			levels.Add( level );
			errors.Add( total / radius );
		}

		return levels.Count == 0 ? null : new LodChain { Levels = levels.ToArray(), Errors = errors.ToArray() };
	}
}
