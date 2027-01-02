using Editor.TerrainEditor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SceneTests;

/// <summary>What the terrain editor does to whole maps, the height files it reads and writes, and where its brushes land.</summary>
[TestClass]
public class TerrainMapsTest
{
	static uint Texel( int under, int over = 0, int blend = 0, bool hole = false ) => new CompactTerrainMaterial( (byte)under, (byte)over, (byte)blend, hole ).Packed;

	static ushort[] Heights( int size, int seed = 1 )
	{
		var random = new Random( seed );
		return Enumerable.Range( 0, size * size ).Select( _ => (ushort)random.Next( 65536 ) ).ToArray();
	}

	[TestMethod]
	public void RemovingAMaterialKeepsTheRestOfThePaint()
	{
		uint[] map = [Texel( 0, 1, 100 ), Texel( 1, 2, 100, hole: true ), Texel( 1, 0, 0 ), Texel( 2, 1, 200 ), Texel( 3, 2, 50 ), Texel( 1, 1, 0 )];
		var before = map.ToArray();

		var result = TerrainMaps.RemapMaterials( map, TerrainMaps.IndicesWithout( 4, 1 ) );

		CollectionAssert.AreEqual( before, map, "the map it was given" );
		Assert.AreEqual( Texel( 0, 0, 0 ), result[0], "blended over with the removed one" );
		Assert.AreEqual( Texel( 1, 1, 0, hole: true ), result[1], "the removed one, blended with another: that shows, and the hole stays" );
		Assert.AreEqual( Texel( 0, 0, 0 ), result[2], "only the removed one: the first" );
		Assert.AreEqual( Texel( 1, 1, 0 ), result[3] );
		Assert.AreEqual( Texel( 2, 1, 50 ), result[4], "others are renumbered" );
		Assert.AreEqual( Texel( 0, 0, 0 ), result[5] );
	}

	[TestMethod]
	[DataRow( 0, 3 )]
	[DataRow( 3, 0 )]
	[DataRow( 1, 2 )]
	[DataRow( 2, 2 )]
	public void ReorderingMaterialsKeepsEachTexelsMaterial( int from, int to )
	{
		string[] names = ["grass", "rock", "sand", "snow"];
		var moved = names.ToList();
		moved.RemoveAt( from );
		moved.Insert( to, names[from] );

		uint[] map = [Texel( 0, 1, 10 ), Texel( 2, 3, 250, hole: true ), Texel( 1, 3, 128 )];
		var result = TerrainMaps.RemapMaterials( map, TerrainMaps.IndicesMoved( 4, from, to ) );
		Assert.ThrowsException<ArgumentException>( () => TerrainMaps.RemapMaterials( [new CompactTerrainMaterial( 1, 31, 120 ).Packed], TerrainMaps.IndicesMoved( 33, 32, 0 ) ) );

		for ( int i = 0; i < map.Length; i++ )
		{
			CompactTerrainMaterial a = new( map[i] ), b = new( result[i] );
			Assert.AreEqual( names[a.BaseTextureId], moved[b.BaseTextureId] );
			Assert.AreEqual( names[a.OverlayTextureId], moved[b.OverlayTextureId] );
			Assert.AreEqual( a.BlendFactor, b.BlendFactor );
			Assert.AreEqual( a.IsHole, b.IsHole );
		}
	}

	[TestMethod]
	public void WeightImagesPaintTheTwoHeaviestAndKeepHoles()
	{
		uint[] map = [Texel( 5, 5, 0, hole: true ), Texel( 0 ), Texel( 3, 1, 9 ), Texel( 0 )];
		byte[] first = [200, 100, 50, 255, 0, 0, 10, 255, 0, 0, 0, 255, 0, 255, 0, 255];
		byte[] second = [0, 0, 0, 0, 30, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

		Assert.IsTrue( TerrainMaps.IsOpaque( first ) );
		Assert.IsFalse( TerrainMaps.IsOpaque( second ) );

		// The first has no alpha to speak of, so the second starts at material 3
		var result = TerrainMaps.PaintFromWeights( map, [first, second], [[0, 1, 2, -1], [3, 4, 5, 6]] );

		Assert.AreEqual( Texel( 0, 1, 85, hole: true ), result[0] );
		Assert.AreEqual( Texel( 3, 2, 63 ), result[1] );
		Assert.AreEqual( map[2], result[2], "no weight anywhere leaves the paint" );
		Assert.AreEqual( Texel( 1, 1, 0 ), result[3] );

		// A texel can have the first 32, and what's painted with any more would be lost
		Assert.AreEqual( Texel( 31, 0, 85, hole: true ), TerrainMaps.PaintFromWeights( map, [first], [[31, 0, -1, -1]] )[0] );
		Assert.ThrowsException<ArgumentException>( () => TerrainMaps.PaintFromWeights( map, [first], [[0, 32, -1, -1]] ) );
	}

	[TestMethod]
	public void ResamplingKeepsFlatGroundEdgesAndPackedTexels()
	{
		var flat = new ushort[64 * 64];
		Array.Fill( flat, (ushort)12345 );
		CollectionAssert.AreEqual( Enumerable.Repeat( (ushort)12345, 128 * 128 ).ToArray(), TerrainMaps.ResampleHeights( flat, 64, 128 ) );

		// A slope stays one, and doesn't slide across the map
		var slope = Enumerable.Range( 0, 64 * 64 ).Select( i => (ushort)(i % 64 * 1000 + 500) ).ToArray();
		var bigger = TerrainMaps.ResampleHeights( slope, 64, 128 );
		for ( int x = 1; x < 127; x++ ) Assert.AreEqual( (x + 0.5) * 500, bigger[128 * 40 + x], 1.0, $"at {x}" );
		var smaller = TerrainMaps.ResampleHeights( slope, 64, 32 );
		for ( int x = 0; x < 32; x++ ) Assert.AreEqual( (x + 0.5) * 2000, smaller[32 * 20 + x], 1.0, $"at {x}" );

		var control = Enumerable.Range( 0, 16 ).Select( i => Texel( i, 31 - i, i * 16, i % 3 == 0 ) ).ToArray();
		var doubled = TerrainMaps.ResampleControl( control, 4, 8 );
		for ( int i = 0; i < 64; i++ ) Assert.AreEqual( control[i / 8 / 2 * 4 + i % 8 / 2], doubled[i] );
		CollectionAssert.AreEqual( control, TerrainMaps.ResampleControl( doubled, 8, 4 ) );

		Assert.ThrowsException<ArgumentException>( () => TerrainMaps.ResampleHeights( flat, 63, 128 ) );
	}

	[TestMethod]
	public void RawHeightsRoundTripAndEightBitIsFullHeight()
	{
		var heights = Heights( 16 );
		CollectionAssert.AreEqual( heights, TerrainHeightFile.ReadRaw( TerrainHeightFile.WriteRaw( heights ), 16, 16 ) );

		var swapped = TerrainHeightFile.WriteRaw( heights );
		for ( int i = 0; i < swapped.Length; i += 2 ) (swapped[i], swapped[i + 1]) = (swapped[i + 1], swapped[i]);
		CollectionAssert.AreEqual( heights, TerrainHeightFile.ReadRaw( swapped, 16, 16, bigEndian: true ) );

		CollectionAssert.AreEqual( new ushort[] { 0, 257, 32896, 65535 }, TerrainHeightFile.ReadRaw( [0, 1, 128, 255], 2, 8 ) );
		CollectionAssert.AreEqual( new ushort[] { 0, 257, 32896, 65535 }, TerrainHeightFile.ReadRaw( [0, 1, 128, 255], 2, 8, bigEndian: true ) );
		Assert.ThrowsException<InvalidDataException>( () => TerrainHeightFile.ReadRaw( new byte[10], 4, 16 ) );
	}

	[TestMethod]
	[DataRow( 1024L * 1024 * 2, ".raw", true, 1024, 16 )]
	[DataRow( 1024L * 1024, ".raw", true, 1024, 8 )]
	[DataRow( 1025L * 1025 * 2, ".r16", true, 1025, 16 )]
	[DataRow( 1000L, ".raw", false, 0, 16 )]
	[DataRow( 0L, ".raw", false, 0, 16 )]
	public void RawSizeIsGuessedFromTheLength( long length, string extension, bool square, int size, int bits )
	{
		Assert.AreEqual( square, TerrainHeightFile.GuessRaw( length, extension, out var guessed, out var depth ) );
		Assert.AreEqual( size, guessed );
		Assert.AreEqual( bits, depth );
	}

	[TestMethod]
	public void PngHeightsKeepSixteenBits()
	{
		var heights = Heights( 64 );
		var png = TerrainHeightFile.WritePng( heights, 64 );
		var read = TerrainHeightFile.ReadImage( png, out var width, out var height, out var bits );

		Assert.AreEqual( (64, 64, 16), (width, height, bits) );
		CollectionAssert.AreEqual( heights, read );

		Assert.ThrowsException<InvalidDataException>( () => TerrainHeightFile.ReadImage( png[..^2000], out _, out _, out _ ) );
	}

	/// <summary>Other programs pick a filter for each row. These rows use every one, in RGBA.</summary>
	[TestMethod]
	public void PngHeightsReadEveryRowFilter()
	{
		const int size = 10;
		var random = new Random( 3 );
		var pixels = new byte[size * size * 8];
		random.NextBytes( pixels );

		using var packed = new MemoryStream();
		using ( var deflater = new System.IO.Compression.ZLibStream( packed, System.IO.Compression.CompressionLevel.Fastest, true ) )
		{
			for ( int y = 0; y < size; y++ )
			{
				int filter = y % 5, stride = size * 8;
				deflater.WriteByte( (byte)filter );
				for ( int i = 0; i < stride; i++ )
				{
					int a = i >= 8 ? pixels[y * stride + i - 8] : 0, b = y > 0 ? pixels[(y - 1) * stride + i] : 0, c = i >= 8 && y > 0 ? pixels[(y - 1) * stride + i - 8] : 0;
					int p = a + b - c, pa = Math.Abs( p - a ), pb = Math.Abs( p - b ), pc = Math.Abs( p - c );
					int guess = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => pa <= pb && pa <= pc ? a : pb <= pc ? b : c };
					deflater.WriteByte( (byte)(pixels[y * stride + i] - guess) );
				}
			}
		}

		var png = new List<byte> { 137, 80, 78, 71, 13, 10, 26, 10 };
		void Chunk( string type, byte[] data )
		{
			png.AddRange( BitConverter.GetBytes( data.Length ).Reverse() );
			png.AddRange( type.Select( c => (byte)c ) );
			png.AddRange( data );
			png.AddRange( new byte[4] );
		}
		Chunk( "IHDR", [0, 0, 0, size, 0, 0, 0, size, 16, 6, 0, 0, 0] );
		Chunk( "IDAT", packed.ToArray()[..20] );
		Chunk( "IDAT", packed.ToArray()[20..] );
		Chunk( "IEND", [] );

		var heights = TerrainHeightFile.ReadImage( png.ToArray(), out _, out _, out var bits );
		Assert.AreEqual( 16, bits );
		for ( int i = 0; i < size * size; i++ ) Assert.AreEqual( pixels[i * 8] << 8 | pixels[i * 8 + 1], heights[i] );
	}

	[TestMethod]
	[DataRow( 24 )]
	[DataRow( 60 )]
	[DataRow( 144 )]
	[DataRow( 500 )]
	public void ABrushHeldStillDabsAtOneRate( int framesPerSecond )
	{
		var stroke = new BrushStroke();
		var dabs = new List<Vector3>();
		stroke.Begin( new Vector3( 5, 5, 5 ), dabs );
		for ( int i = 0; i < framesPerSecond * 2; i++ ) stroke.Move( new Vector3( 5, 5, 5 ), 1f / framesPerSecond, 100, dabs );

		Assert.AreEqual( 121, dabs.Count, 1, "two seconds of them" );
		Assert.IsTrue( dabs.All( x => x == new Vector3( 5, 5, 5 ) ) );
	}

	[TestMethod]
	[DataRow( 30 )]
	[DataRow( 60 )]
	[DataRow( 240 )]
	public void AFastStrokeHasNoGaps( int framesPerSecond )
	{
		var stroke = new BrushStroke();
		var dabs = new List<Vector3>();
		stroke.Begin( 0, dabs );
		for ( int i = 1; i <= framesPerSecond; i++ ) stroke.Move( new Vector3( 20000f * i / framesPerSecond, 0, 0 ), 1f / framesPerSecond, 50, dabs );

		for ( int i = 1; i < dabs.Count; i++ ) Assert.IsTrue( dabs[i].x - dabs[i - 1].x is > 0 and < 100.5f, $"{dabs[i - 1].x} to {dabs[i].x}" );
		Assert.AreEqual( 20000, dabs[^1].x, 100 );
	}

	[TestMethod]
	public void AHitchIsNotTimeHeld()
	{
		var stroke = new BrushStroke();
		var dabs = new List<Vector3>();
		stroke.Begin( 0, dabs );
		stroke.Move( 0, 5, 100, dabs );
		Assert.AreEqual( 7, dabs.Count );

		stroke.Move( new Vector3( 1e6f, 0, 0 ), 0.01f, 1, dabs );
		Assert.AreEqual( 7 + BrushStroke.MaxDabs, dabs.Count );
	}
}
