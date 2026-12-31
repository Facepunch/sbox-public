using Sandbox.AssetCompiler.Meshes;

namespace TestAssetCompiler;

[TestClass]
public class CodecTest
{
	/// <summary>A grid of quads, two triangles each.</summary>
	static uint[] Grid( int size )
	{
		var indices = new List<uint>();
		for ( var y = 0; y < size; y++ )
			for ( var x = 0; x < size; x++ )
			{
				var a = (uint)(y * (size + 1) + x);
				indices.AddRange( [a, a + 1, a + (uint)size + 2, a, a + (uint)size + 2, a + (uint)size + 1] );
			}
		return [.. indices];
	}

	/// <summary>Each triangle from its lowest corner, in order.</summary>
	static (uint, uint, uint)[] Triangles( uint[] indices ) => [.. indices.Chunk( 3 ).Select( x =>
	{
		var first = Array.IndexOf( x, x.Min() );
		return (x[first], x[(first + 1) % 3], x[(first + 2) % 3]);
	} )];

	[TestMethod]
	[DataRow( 4, 1 )]
	[DataRow( 12, 17 )]
	[DataRow( 32, 256 )]
	[DataRow( 28, 257 )]
	[DataRow( 32, 1000 )]
	[DataRow( 256, 100 )]
	public void VerticesComeBack( int stride, int count )
	{
		// Some that barely change, some that do, shorts that grow, and noise
		var random = new Random( stride * count );
		var vertices = new byte[stride * count];
		for ( var i = 0; i < count; i++ )
			for ( var k = 0; k < stride; k++ )
			{
				vertices[i * stride + k] = (k / 4 % 5) switch
				{
					0 => 7,
					1 => (byte)random.Next( 256 ),
					2 => (byte)(i + random.Next( 3 )),
					3 => (byte)(i * 77 >> k % 2 * 8),
					_ => (byte)(i % 50 == 0 ? random.Next( 256 ) : 1),
				};
			}
		CollectionAssert.AreEqual( vertices, MeshoptDecoder.Vertices( VertexCodec.Encode( vertices, stride ), count, stride ) );
	}

	[TestMethod]
	public void SmoothVerticesAreSmaller()
	{
		var vertices = new byte[16 * 1000];
		for ( var i = 0; i < 1000; i++ ) BitConverter.TryWriteBytes( vertices.AsSpan( i * 16 ), i * 3 );
		Assert.IsTrue( VertexCodec.Encode( vertices, 16 ).Length < vertices.Length / 16 );
	}

	[TestMethod]
	public void TrianglesComeBack()
	{
		var grid = Grid( 40 );
		var ordered = TriangleOrder.ForVertexCache( grid, 41 * 41 );
		var random = new Random( 5 );
		var noise = new uint[300];
		for ( var i = 0; i < noise.Length; i += 3 ) (noise[i], noise[i + 1], noise[i + 2]) = ((uint)random.Next( 1 << 24 ), (uint)random.Next( 1 << 24 ), (uint)random.Next( 1 << 24 ));
		foreach ( var indices in (uint[][])[grid, ordered, noise, [], [0, 1, 2], [5, 5, 5, 4, 3, 2]] )
		{
			CollectionAssert.AreEqual( Triangles( indices ), Triangles( MeshoptDecoder.Triangles( IndexCodec.Encode( indices ), indices.Length ) ) );
		}
		Assert.IsTrue( IndexCodec.Encode( ordered ).Length < ordered.Length, "Most triangles are a byte" );
	}

	[TestMethod]
	public void OrderingKeepsTriangles()
	{
		var grid = Grid( 30 );
		var random = new Random( 1 );
		var shuffled = grid.Chunk( 3 ).OrderBy( _ => random.Next() ).SelectMany( x => x ).ToArray();
		var positions = Enumerable.Range( 0, 31 * 31 ).Select( i => new Vector3( i % 31, i / 31, MathF.Sin( i % 31 ) ) ).ToArray();

		var ordered = TriangleOrder.ForVertexCache( shuffled, positions.Length );
		CollectionAssert.AreEquivalent( Triangles( grid ), Triangles( ordered ) );
		Assert.IsTrue( Misses( ordered ) < Misses( shuffled ) / 2, "It reuses vertices" );

		var visible = TriangleOrder.ForOverdraw( ordered, positions, 1.05f );
		CollectionAssert.AreEquivalent( Triangles( grid ), Triangles( visible ) );
		Assert.IsTrue( Misses( visible ) < Misses( ordered ) * 1.2f );

		var (numbers, count) = TriangleOrder.ForVertexFetch( visible, positions.Length + 5 );
		Assert.AreEqual( positions.Length, count, "Only those that are used" );
		CollectionAssert.AreEquivalent( Enumerable.Range( 0, count ).ToArray(), numbers.Select( x => (int)x ).Where( x => x >= 0 && x < count ).ToArray() );
		var highest = -1;
		foreach ( var index in visible )
		{
			Assert.IsTrue( numbers[index] <= highest + 1 );
			highest = Math.Max( highest, (int)numbers[index] );
		}
	}

	/// <summary>How many vertices are transformed with the last 16 kept.</summary>
	static int Misses( uint[] indices )
	{
		var kept = new Queue<uint>();
		var misses = 0;
		foreach ( var index in indices )
		{
			if ( kept.Contains( index ) ) continue;
			misses++;
			kept.Enqueue( index );
			if ( kept.Count > 16 ) kept.Dequeue();
		}
		return misses;
	}
}
