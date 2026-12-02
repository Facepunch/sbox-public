using Borealis.Backend;
using Borealis.Backend.Lods;
using Borealis.Backend.Meshlets;
using Borealis.Source2;
using System.IO;
using V3 = System.Numerics.Vector3;

namespace BorealisVulkanTests;

/// <summary>
/// Generated LODs (docs/reference/borealis-gpu-driven.md, "Generated LODs"): what <see cref="LodBuilder"/> makes of a range
/// with meshoptimizer's simplifier.
/// </summary>
[TestClass]
public class LodTests
{
	static void UseEngineLibrary()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !MeshOptimizer.Available ) Missing.Content( "meshopt isn't built" );
	}

	/// <summary>A grid of quads, two triangles each, its vertices from <paramref name="first"/>, at heights from <paramref name="height"/>.</summary>
	static (uint[] Indices, V3[] Positions) Grid( int side, uint first, Func<int, int, float> height )
	{
		var positions = new V3[(side + 1) * (side + 1)];
		for ( int y = 0; y <= side; y++ )
			for ( int x = 0; x <= side; x++ ) positions[y * (side + 1) + x] = new V3( x, y, height( x, y ) );

		var indices = new List<uint>();
		for ( int y = 0; y < side; y++ )
		{
			for ( int x = 0; x < side; x++ )
			{
				var a = first + (uint)(y * (side + 1) + x);
				var b = a + 1;
				var c = a + (uint)(side + 1);
				var d = c + 1;
				indices.AddRange( [a, b, c, b, d, c] );
			}
		}

		return (indices.ToArray(), positions);
	}

	/// <summary>
	/// Each level has at most the config's share of the last's triangles, reuses the range's vertices, keeps its border
	/// within about its error of the range's (borders aren't locked: a seam with a neighbouring range opens by about the error,
	/// which is meshoptimizer's estimate), and errors only grow down the chain.
	/// </summary>
	[TestMethod]
	public void LevelsShrinkKeepBordersAndGrowInError()
	{
		const float BorderSlack = 1.25f;
		UseEngineLibrary();
		const uint First = 1000;
		const int BaseVertex = 5;
		const int Side = 40;
		var (indices, positions) = Grid( Side, First, ( x, y ) => MathF.Sin( x * 0.3f ) * MathF.Cos( y * 0.2f ) * 2 );
		V3 Position( int vertex ) => positions[vertex - BaseVertex - (int)First];

		var config = LodConfig.Default;
		var chain = LodBuilder.Build( indices, Position, BaseVertex, config );
		Assert.IsNotNull( chain );
		Assert.IsTrue( chain.Levels.Length is > 0 and <= LodStore.MaxLevels );
		Assert.AreEqual( chain.Levels.Length, chain.Errors.Length );

		var border = new HashSet<uint>();
		for ( int i = 0; i <= Side; i++ )
		{
			border.Add( First + (uint)i );
			border.Add( First + (uint)(Side * (Side + 1) + i) );
			border.Add( First + (uint)(i * (Side + 1)) );
			border.Add( First + (uint)(i * (Side + 1) + Side) );
		}

		// Errors are a share of the range's radius (half its box's diagonal)
		var radius = (positions.Aggregate( V3.Max ) - positions.Aggregate( V3.Min )).Length() * 0.5f;
		var last = indices.Length;
		var error = 0f;
		foreach ( var (level, k) in chain.Levels.Select( ( l, k ) => (l, k) ) )
		{
			Assert.AreEqual( 0, level.Length % 3 );
			Assert.IsTrue( level.Length <= last * config.KeepRatio, $"level {k + 1}: {level.Length} indices after {last}" );
			Assert.IsTrue( level.All( i => i >= First && i < First + positions.Length ), $"level {k + 1} names a vertex outside the range" );
			var edges = OpenEdges( level );
			var moved = border.Max( v => DistanceToEdges( Position( (int)v + BaseVertex ), edges, Position, BaseVertex ) ) / radius;
			// meshoptimizer's error is its quadrics' estimate (distance to the planes it keeps), not a bound on how far a free
			// border's edges move: built with MSVC this grid's first level moves its border 9% past it, with GCC under it
			Assert.IsTrue( moved <= chain.Errors[k] * BorderSlack, $"level {k + 1}'s border moved {moved} of the range's radius, over its error {chain.Errors[k]} (x {BorderSlack})" );
			Assert.IsTrue( chain.Errors[k] >= error && float.IsFinite( chain.Errors[k] ), $"level {k + 1}'s error {chain.Errors[k]} after {error}" );
			(last, error) = (level.Length, chain.Errors[k]);
		}
	}

	/// <summary>The edges of <paramref name="indices"/> only one triangle has: its border.</summary>
	static List<(uint A, uint B)> OpenEdges( uint[] indices )
	{
		var count = new Dictionary<(uint, uint), int>();
		for ( int t = 0; t < indices.Length; t += 3 )
		{
			for ( int e = 0; e < 3; e++ )
			{
				var (a, b) = (indices[t + e], indices[t + (e + 1) % 3]);
				var key = a < b ? (a, b) : (b, a);
				count[key] = count.GetValueOrDefault( key ) + 1;
			}
		}

		return count.Where( c => c.Value == 1 ).Select( c => c.Key ).ToList();
	}

	/// <summary>How far <paramref name="point"/> is from the nearest of <paramref name="edges"/>.</summary>
	static float DistanceToEdges( V3 point, List<(uint A, uint B)> edges, Func<int, V3> position, int baseVertex )
	{
		var nearest = float.MaxValue;
		foreach ( var (a, b) in edges )
		{
			var (p, q) = (position( (int)a + baseVertex ), position( (int)b + baseVertex ));
			var along = Math.Clamp( V3.Dot( point - p, q - p ) / MathF.Max( (q - p).LengthSquared(), 1e-12f ), 0, 1 );
			nearest = MathF.Min( nearest, V3.Distance( point, p + (q - p) * along ) );
		}

		return nearest;
	}

	/// <summary>A flat range simplifies with next to no error (a thousandth of its size); one under the config's triangles gets no levels.</summary>
	[TestMethod]
	public void FlatRangesCostNothingAndSmallOnesAreLeft()
	{
		UseEngineLibrary();
		var (indices, positions) = Grid( 20, 0, ( _, _ ) => 0 );
		var chain = LodBuilder.Build( indices, v => positions[v], 0, LodConfig.Default );
		Assert.IsNotNull( chain );
		Assert.IsTrue( chain.Errors.All( e => e < 1e-3f ), string.Join( ", ", chain.Errors ) );

		var (small, smallPositions) = Grid( 5, 0, ( x, y ) => x * y );
		Assert.IsNull( LodBuilder.Build( small, v => smallPositions[v], 0, LodConfig.Default ) );
	}
}
