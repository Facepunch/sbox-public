using Editor.TerrainEditor;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SceneTests.Components;

/// <summary>The terrain editor's brushes on terrains whose maps stream, against the same strokes on one whose maps are whole.</summary>
[TestClass]
public class TerrainBrushStreamingTests
{
	const int Size = TerrainRegion.Size * 2;
	const float Units = 40, Height = 6000;

	// Pools that a map this big is whole in, that only its heights are, and that nothing is
	const int Whole = 0, HeightsWhole = 9, Streamed = 5;

	// Three regions around a gap
	static TerrainStorage Storage()
	{
		var storage = new TerrainStorage { TerrainSize = TerrainRegion.Size * Units, TerrainHeight = Height };
		storage.AddRegion( new( 1, 0 ) );
		storage.AddRegion( new( 0, 1 ) );
		storage.Materials.Add( new TerrainMaterial() );
		storage.Materials.Add( new TerrainMaterial() );

		var heights = new ushort[Size * Size];
		for ( int i = 0; i < heights.Length; i++ )
			heights[i] = (ushort)(30000 + 12000 * MathF.Sin( i % Size * 0.021f ) * MathF.Cos( i / Size * 0.017f ) + i * 7919 % 300);

		TerrainMaps.Set( storage, heights );
		return storage;
	}

	// Until the tiles a view wants are there
	static void Settle( Action frame )
	{
		for ( int i = 0; i < 20; i++ )
		{
			frame();
			System.Threading.Thread.Sleep( 5 );
		}
	}

	static void WithTerrain( int megabytes, Action<Terrain, TerrainBrush, Action> test )
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		int pool = Terrain.PoolMegabytes;
		Terrain.PoolMegabytes = megabytes;
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var terrain = scene.CreateObject().Components.Create<Terrain>( false );
			terrain.Storage = Storage();
			terrain.Enabled = true;
			CheckStreams( terrain, megabytes );

			using var camera = new SceneCamera( "terrain" ) { World = scene.SceneWorld, FieldOfView = 70, ZFar = 200000, Position = new Vector3( 19000, 17000, 12000 ), Rotation = new Angles( 90, 0, 0 ) };
			using var bitmap = new Bitmap( 320, 200 );
			void Frame()
			{
				scene.GameTick();
				camera.RenderToBitmap( bitmap );
			}

			Settle( Frame );
			using var white = Texture.Create( 32, 32, ImageFormat.I8 ).WithData( Enumerable.Repeat( (byte)255, 32 * 32 ).ToArray() ).Finish();
			using var brush = new TerrainBrush { Texture = white, Radius = 900 };
			test( terrain, brush, Frame );
		}
		finally
		{
			Terrain.PoolMegabytes = pool;
			scene.Destroy();
		}
	}

	static void CheckStreams( Terrain terrain, int megabytes )
	{
		Assert.AreEqual( megabytes != Whole, terrain._stream is not null );
		if ( terrain._stream is null ) return;

		Assert.AreEqual( megabytes == Streamed, terrain._stream.Heights is not null );
		Assert.IsNotNull( terrain._stream.Surface );
		Assert.IsNotNull( terrain.Storage.Tiles, "the whole maps are in memory" );
	}

	sealed record Stroke( string Name, Terrain.SyncFlags Flags, Vector2 From, Vector2 To, Func<Terrain, TerrainBrush, Vector3, RectInt> Edit );

	static Stroke Sculpt( SculptMode mode, Vector2 from, Vector2 to, float strength = 1 ) =>
		new( $"{mode} {strength}", mode == SculptMode.Hole ? Terrain.SyncFlags.Control : Terrain.SyncFlags.Height, from, to,
			( terrain, brush, at ) => brush.Sculpt( terrain, mode, [new( at, 20, strength ), new( at + new Vector3( 150, 90 ), 50, strength )] ) );

	// Over the edges between regions and into the gap, along the map's edges, and all over
	static readonly Stroke[] Strokes =
	[
		Sculpt( SculptMode.RaiseLower, new( 440, 380 ), new( 620, 560 ) ),
		Sculpt( SculptMode.Smooth, new( 380, 520 ), new( 700, 500 ) ),
		Sculpt( SculptMode.Noise, new( 0, 0 ), new( 130, 20 ) ),
		Sculpt( SculptMode.RaiseLower, new( 1020, 100 ), new( 1010, 520 ), -1 ),
		new( "Erode", Terrain.SyncFlags.Height, new( 500, 700 ), new( 510, 1020 ), ( terrain, brush, at ) => brush.Erode( terrain, 10, [new( at, 0, 1 )] ) ),
		new( "Flatten", Terrain.SyncFlags.Height, new( 600, 300 ), new( 500, 300 ), ( terrain, brush, at ) => brush.Flatten( terrain, at.WithZ( 2500 ), new Vector3( 0.1f, 0.2f, 1 ).Normal, [new( at, 0, 1 )] ) ),
		new( "Ramp", Terrain.SyncFlags.Height, new( 100, 100 ), new( 100, 100 ), ( terrain, brush, at ) => brush.Ramp( terrain, at.WithZ( 1000 ), at + new Vector3( 28000, 9000, 4000 ), 1, 0.5f ) ),
		Sculpt( SculptMode.Hole, new( 470, 470 ), new( 560, 530 ) ),
		Sculpt( SculptMode.Hole, new( 500, 480 ), new( 520, 500 ), -1 ),
		new( "Paint", Terrain.SyncFlags.Control, new( 300, 505 ), new( 800, 515 ), ( terrain, brush, at ) => brush.Paint( terrain, 1, new Vector2( 5, 40 ), new Vector2( 1000, 5000 ), [new( at, 0, 0.7f )] ) ),
		new( "Smooth all", Terrain.SyncFlags.Height, default, default, ( terrain, brush, _ ) => brush.Sculpt( terrain, SculptMode.Smooth, default ) ),
		new( "Paint all", Terrain.SyncFlags.Control, default, default, ( terrain, brush, _ ) => brush.Paint( terrain, 1, new Vector2( 0, 10 ), new Vector2( 0, Height ), default, 0.5f ) ),
	];

	static RectInt Draw( Stroke stroke, Terrain terrain, TerrainBrush brush, Action between )
	{
		RectInt? all = null;
		for ( int i = 0; i < 5; i++ )
		{
			var region = stroke.Edit( terrain, brush, new Vector3( Vector2.Lerp( stroke.From, stroke.To, i / 4f ) * Units, 0 ) );
			if ( all is { } before ) region.Add( before );
			all = region;
			between();
		}

		return all.Value;
	}

	static (ushort[] Heights, uint[] Control) Maps( Terrain terrain ) => (TerrainMaps.Heights( terrain.Storage ), TerrainMaps.Control( terrain.Storage ));

	static void AreEqual( (ushort[] Heights, uint[] Control) expected, (ushort[] Heights, uint[] Control) actual, string when )
	{
		int height = expected.Heights.AsSpan().CommonPrefixLength( actual.Heights ), control = expected.Control.AsSpan().CommonPrefixLength( actual.Control );
		Assert.AreEqual( Size * Size, height, $"heights {when} at {height % Size}, {height / Size}" );
		Assert.AreEqual( Size * Size, control, $"control {when} at {control % Size}, {control / Size}" );
	}

	/// <summary>
	/// Every loaded tile has what the map does, which is in the edit's textures until it's read back. Normals are close until then, and the
	/// finest tiles' are the only ones that are near where those textures end.
	/// </summary>
	static void CheckTiles( Terrain terrain, string when )
	{
		if ( terrain._stream is not { } stream ) return;

		var (heights, control) = Maps( terrain );
		bool read = terrain._edit is not { Heights.Texture: not null } and not { Control.Texture: not null };
		Lay( terrain._edit?.Heights ?? default, heights, ImageFormat.R16 );
		Lay( terrain._edit?.Control ?? default, control, ImageFormat.R32_UINT );

		if ( stream.Heights is not null ) Check( stream.Heights, stream.HeightTexture, heights, ImageFormat.R16 );
		Check( stream.Surface, stream.ControlTexture, control, ImageFormat.R32_UINT );

		var normals = Pixels<uint>( stream.NormalTexture, ImageFormat.RG1616 );
		var around = new ushort[TerrainTiles.NormalHeights * TerrainTiles.NormalHeights];
		var expected = new uint[TerrainTiles.Samples * TerrainTiles.Samples];
		foreach ( var tile in stream.Surface.LoadedIn( new( 0, 0, Size, Size ) ) )
		{
			var (level, x, y) = stream.Surface.Unpack( tile );
			if ( level > 0 && !read ) continue;

			TerrainTiles.Cut<ushort>( heights, Size, level, x, y, 1, around );
			TerrainTiles.Normals( around, Size, level, x, y, Units / Height, expected );
			var (left, top) = stream.Surface.SlotTexel( stream.Surface.Slot( tile ) );
			for ( int i = 0; i < expected.Length; i++ )
			{
				int column = i % TerrainTiles.Samples, row = i / TerrainTiles.Samples;
				if ( (x * TerrainTiles.Texels + column) << level >= TerrainRegion.Size && (y * TerrainTiles.Texels + row) << level >= TerrainRegion.Size ) continue;

				uint actual = normals[(top + row) * stream.NormalTexture.Width + left + column];
				int off = Math.Max( Math.Abs( (int)(actual & 0xFFFF) - (int)(expected[i] & 0xFFFF) ), Math.Abs( (int)(actual >> 16) - (int)(expected[i] >> 16) ) );
				Assert.IsTrue( off <= (read ? 0 : 3), $"normal {when}, tile {x}, {y} at level {level}, sample {column}, {row} is {off} off" );
			}
		}

		void Check<T>( TerrainTilePool pool, Texture texture, T[] map, ImageFormat format ) where T : unmanaged
		{
			var pixels = Pixels<T>( texture, format );
			var samples = new T[TerrainTiles.Samples * TerrainTiles.Samples];
			int tiles = 0;
			foreach ( var tile in pool.LoadedIn( new( 0, 0, Size, Size ) ) )
			{
				tiles++;
				var (level, x, y) = pool.Unpack( tile );
				var (left, top) = pool.SlotTexel( pool.Slot( tile ) );
				TerrainTiles.Cut<T>( map, Size, level, x, y, 0, samples );
				for ( int i = 0; i < samples.Length; i++ )
				{
					// Nothing's drawn past the gap's first texels
					int column = i % TerrainTiles.Samples, row = i / TerrainTiles.Samples;
					if ( (x * TerrainTiles.Texels + column) << level > TerrainRegion.Size && (y * TerrainTiles.Texels + row) << level > TerrainRegion.Size ) continue;

					Assert.AreEqual( samples[i], pixels[(top + row) * texture.Width + left + column], $"{typeof( T ).Name} {when}, tile {x}, {y} at level {level}, sample {column}, {row}" );
				}
			}

			Assert.IsTrue( tiles > 5, $"{tiles}" );
		}
	}

	static T[] Pixels<T>( Texture texture, ImageFormat format ) where T : unmanaged
	{
		var pixels = new T[texture.Width * texture.Height];
		texture.GetPixels<T>( (0, 0, texture.Width, texture.Height), 0, 0, pixels, format );
		return pixels;
	}

	static void Lay<T>( TerrainEdit.Part part, T[] map, ImageFormat format ) where T : unmanaged
	{
		if ( part.Texture is null ) return;

		var pixels = Pixels<T>( part.Texture, format );
		for ( int y = 0; y < part.Region.Height; y++ )
			pixels.AsSpan( y * part.Region.Width, part.Region.Width ).CopyTo( map.AsSpan( (part.Region.Top + y) * Size + part.Region.Left ) );
	}

	static List<(ushort[], uint[])> _whole;

	// The maps after each stroke on a terrain whose maps are whole
	static List<(ushort[], uint[])> OnWholeMaps()
	{
		if ( _whole is not null ) return _whole;

		var maps = new List<(ushort[], uint[])>();
		WithTerrain( Whole, ( terrain, brush, frame ) =>
		{
			foreach ( var stroke in Strokes )
			{
				terrain.SyncCPUTexture( stroke.Flags, Draw( stroke, terrain, brush, frame ) );
				maps.Add( Maps( terrain ) );
			}
		} );

		return _whole = maps;
	}

	/// <summary>
	/// Strokes leave a streamed terrain's maps as they'd leave whole ones, without it stopping. Its tiles show them as they're made, once they're
	/// read back, and when they're undone.
	/// </summary>
	[TestMethod]
	[DataRow( HeightsWhole )]
	[DataRow( Streamed )]
	public void StrokesAreAsOnWholeMaps( int megabytes )
	{
		var whole = OnWholeMaps();
		WithTerrain( megabytes, ( terrain, brush, frame ) =>
		{
			for ( int i = 0; i < Strokes.Length; i++ )
			{
				var (stroke, was) = (Strokes[i], Maps( terrain ));
				var region = Draw( stroke, terrain, brush, frame );
				Assert.IsNotNull( terrain._edit );
				CheckTiles( terrain, $"during {stroke.Name}" );

				var before = new TerrainSnapshot( terrain.Storage );
				terrain.SyncCPUTexture( stroke.Flags, region );
				var after = new TerrainSnapshot( terrain.Storage );
				Assert.IsNull( terrain._edit.Heights.Texture );
				Assert.IsNull( terrain._edit.Control.Texture );
				Assert.AreEqual( 0, terrain._unread.Count );
				AreEqual( whole[i], Maps( terrain ), $"after {stroke.Name}" );
				CheckTiles( terrain, $"after {stroke.Name}" );

				before.Restore( terrain.Storage, after );
				terrain.ApplyStorageChanges( stroke.Flags, region );
				AreEqual( was, Maps( terrain ), $"undoing {stroke.Name}" );
				CheckTiles( terrain, $"undoing {stroke.Name}" );

				after.Restore( terrain.Storage, before );
				terrain.ApplyStorageChanges( stroke.Flags, region );
				frame();
				AreEqual( whole[i], Maps( terrain ), $"redoing {stroke.Name}" );
				CheckTiles( terrain, $"redoing {stroke.Name}" );
				CheckStreams( terrain, megabytes );
			}
		} );
	}

	/// <summary>
	/// Another scene can have the same terrain. A stroke in one is of the ground as the other left it, each draws what the other did, and both have
	/// the ground a third adds.
	/// </summary>
	[TestMethod]
	[DataRow( Whole )]
	[DataRow( HeightsWhole )]
	[DataRow( Streamed )]
	public void StrokesKeepWhatAnotherSceneDid( int megabytes )
	{
		var whole = OnWholeMaps();
		WithTerrain( megabytes, ( terrain, brush, frame ) =>
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();
			try
			{
				var other = scene.CreateObject().Components.Create<Terrain>( false );
				other.Storage = terrain.Storage;
				other.Enabled = true;
				CheckStreams( other, megabytes );

				int modified = 0;
				terrain.OnTerrainModified += ( _, _ ) => modified++;
				for ( int i = 0; i < Strokes.Length; i++ )
				{
					var (stroke, isOther) = (Strokes[i], i % 3 != 1);
					var edited = isOther ? other : terrain;
					edited.SyncCPUTexture( stroke.Flags, Draw( stroke, edited, brush, () => { } ) );
					AreEqual( whole[i], Maps( terrain ), $"after {stroke.Name}" );
					if ( !isOther ) CheckTiles( terrain, $"after {stroke.Name}" );

					// It's caught up once it's been drawn. Some strokes start before that
					if ( i % 2 == 0 ) continue;

					int before = modified;
					frame();
					CheckTiles( terrain, $"drawn after {stroke.Name}" );
					Assert.AreEqual( before + (isOther ? 1 : 0), modified, stroke.Name );
					frame();
					Assert.AreEqual( before + (isOther ? 1 : 0), modified, stroke.Name );
				}

				CheckStreams( terrain, megabytes );
				CheckStreams( other, megabytes );
				var (heights, control) = Maps( terrain );
				CollectionAssert.AreEqual( heights, Pixels<ushort>( terrain.HeightMap, ImageFormat.R16 ) );
				CollectionAssert.AreEqual( control, Pixels<uint>( terrain.ControlMap, ImageFormat.R32_UINT ) );

				// The maps get bigger
				other.Storage.AddRegion( new( 2, 0 ) );
				other.Create();
				Assert.AreEqual( TerrainRegion.Size * 3, terrain.HeightMap.Width );
				Assert.IsTrue( terrain.CanUpdateCollider() );

				// So does the ground's height, and a script can have its own way to change the maps
				modified = 0;
				other.TerrainHeight = Height * 2;
				frame();
				Assert.AreEqual( 1, modified );
				other.SyncGPUTexture();
				frame();
				Assert.AreEqual( 2, modified );
			}
			finally
			{
				scene.Destroy();
			}
		} );
	}

	/// <summary>What's been drawn and not read back stays when the maps get other textures: the whole ones, or pools of another size.</summary>
	[TestMethod]
	[DataRow( HeightsWhole, Whole )]
	[DataRow( Streamed, Whole )]
	[DataRow( HeightsWhole, Streamed )]
	[DataRow( Streamed, HeightsWhole )]
	public void UnreadStrokesOutliveTheirTextures( int megabytes, int then )
	{
		var whole = OnWholeMaps();
		WithTerrain( megabytes, ( terrain, brush, frame ) =>
		{
			var region = Draw( Strokes[0], terrain, brush, frame );
			if ( then == Whole )
			{
				_ = terrain.HeightMap;
			}
			else
			{
				Terrain.PoolMegabytes = then;
				Settle( frame );
			}

			CheckStreams( terrain, then );
			CheckTiles( terrain, "in the other textures" );
			terrain.SyncCPUTexture( Strokes[0].Flags, region );
			AreEqual( whole[0], Maps( terrain ), "read back" );
			CheckTiles( terrain, "read back" );
		} );
	}

	/// <summary>An edit on whole maps is only in their textures, so they're there until it's been read back, whatever the pool's size is by then.</summary>
	[TestMethod]
	[DataRow( HeightsWhole )]
	[DataRow( Streamed )]
	public void UnreadStrokesKeepTheWholeMaps( int then )
	{
		var whole = OnWholeMaps();
		WithTerrain( Whole, ( terrain, brush, frame ) =>
		{
			for ( int i = 0; i < Strokes.Length; i++ )
			{
				var region = Draw( Strokes[i], terrain, brush, frame );
				if ( i == 0 || i == Strokes.Length - 1 ) Terrain.PoolMegabytes = then;
				Settle( frame );
				CheckStreams( terrain, Whole );
				if ( i == 0 ) Terrain.PoolMegabytes = Whole;
				terrain.SyncCPUTexture( Strokes[i].Flags, region );
				AreEqual( whole[i], Maps( terrain ), Strokes[i].Name );
			}

			Settle( frame );
			CheckStreams( terrain, then );
			CheckTiles( terrain, "once it's read back" );
		} );
	}
}
