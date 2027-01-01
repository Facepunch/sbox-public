using System;
using System.Linq;

namespace SceneTests.Components;

/// <summary>A terrain whose maps are bigger than its pool, on a GPU.</summary>
[TestClass]
public class TerrainStreamingTests
{
	const int Resolution = 1024;
	const float Units = 40, Height = 6000;

	static TerrainStorage Storage()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( Resolution );
		storage.TerrainSize = Resolution * Units;
		storage.TerrainHeight = Height;
		for ( int y = 0; y < Resolution; y++ )
			for ( int x = 0; x < Resolution; x++ )
				storage.HeightMap[y * Resolution + x] = (ushort)(30000 + 12000 * MathF.Sin( x * 0.021f ) * MathF.Cos( y * 0.017f ) + 100 * MathF.Sin( x * 0.4f + y * 0.3f ));

		return storage;
	}

	// As a game has it, loaded with its maps still stored
	static TerrainStorage StoredStorage()
	{
		var storage = Storage();
		var json = storage.SerializeForFile().ToJsonString();
		var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
		loaded.LoadFromJson( json );
		Assert.IsNotNull( loaded.Tiles );
		return loaded;
	}

	static void WithTerrain( int megabytes, Action<Scene, Terrain> test, bool stored = false ) =>
		WithTerrain( megabytes, test, stored ? StoredStorage : Storage );

	static void WithTerrain( int megabytes, Action<Scene, Terrain> test, Func<TerrainStorage> make )
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		int pool = Terrain.PoolMegabytes;
		Terrain.PoolMegabytes = megabytes;
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var go = scene.CreateObject();
			var terrain = go.Components.Create<Terrain>( false );
			terrain.Storage = make();
			terrain.Enabled = true;
			test( scene, terrain );
		}
		finally
		{
			Terrain.PoolMegabytes = pool;
			scene.Destroy();
		}
	}

	/// <summary>Tiles can't be picked by less than no pixels at all.</summary>
	[TestMethod]
	public void TexelsAreNeverNegativePixels()
	{
		float before = Terrain.TexelPixels;
		try
		{
			ConVarSystem.SetValue( "r_terrain_texel_pixels", "-1", true );
			Assert.AreEqual( 0.1f, Terrain.TexelPixels );
			WithTerrain( 5, ( scene, terrain ) =>
			{
				Assert.IsNotNull( terrain._stream );
				scene.GameTick();
			} );
		}
		finally
		{
			Terrain.TexelPixels = before;
		}
	}

	/// <summary>
	/// Ground drawn from pools of tiles is the ground drawn from whole maps, from high up, where tiles of several levels meet, and
	/// close to. A page or a tile's edge a texel out shows as cracks and seams.
	/// </summary>
	[TestMethod]
	public void StreamedGroundIsTheWholeGround()
	{
		(Vector3 Position, Angles Look)[] views =
		[
			(new Vector3( 4000, 4000, 9000 ), new Angles( 40, 45, 0 )),
			(new Vector3( 20480, 20480, 5200 ), new Angles( 25, 200, 0 )),
			(new Vector3( 30000, 9000, 7000 ), new Angles( 90, 0, 0 )),
		];

		Color32[][] Pictures( int megabytes, bool streams, bool stored = false )
		{
			Color32[][] pictures = null;
			WithTerrain( megabytes, ( scene, terrain ) =>
			{
				Assert.AreEqual( streams, terrain._stream is { Heights: not null, Surface: not null } );
				_ = new SceneDirectionalLight( scene.SceneWorld, Rotation.From( 45, 30, 0 ), Color.White );
				using var camera = new SceneCamera( "terrain" ) { World = scene.SceneWorld, FieldOfView = 70, ZFar = 200000, BackgroundColor = Color.Black };
				using var bitmap = new Bitmap( 320, 200 );
				pictures = views.Select( view =>
				{
					camera.Position = view.Position;
					camera.Rotation = view.Look;
					for ( int i = 0; i < 30; i++ )
					{
						scene.GameTick();
						camera.RenderToBitmap( bitmap );
						System.Threading.Thread.Sleep( 5 );
					}

					return bitmap.GetPixels32();
				} ).ToArray();

				if ( streams ) Assert.IsNotNull( terrain._stream, "still streaming after drawing" );
				if ( stored ) Assert.IsNotNull( terrain.Storage.Tiles, "drawing unpacked the whole maps" );
			}, stored );

			return pictures;
		}

		var whole = Pictures( 0, streams: false );
		var streamed = Pictures( 5, streams: true );
		for ( int view = 0; view < views.Length; view++ )
		{
			Assert.IsTrue( whole[view].Count( p => p.r + p.g + p.b > 30 ) > whole[view].Length / 3, $"view {view} sees ground" );

			int differ = whole[view].Zip( streamed[view] ).Count( p => Math.Abs( p.First.r - p.Second.r ) + Math.Abs( p.First.g - p.Second.g ) + Math.Abs( p.First.b - p.Second.b ) > 12 );

			// Far off, coarser tiles differ a little. One texel out, a fifth of the pixels do
			Assert.IsTrue( differ < whole[view].Length / 10, $"view {view}: {differ} of {whole[view].Length} pixels differ" );
		}

		// From stored maps the pictures are the same ones
		var storedWhole = Pictures( 0, streams: false, stored: true );
		var storedStreamed = Pictures( 5, streams: true, stored: true );
		for ( int view = 0; view < views.Length; view++ )
		{
			CollectionAssert.AreEqual( whole[view], storedWhole[view], $"view {view}, whole on the GPU" );
			CollectionAssert.AreEqual( streamed[view], storedStreamed[view], $"view {view}, streamed" );
		}
	}

	/// <summary>The normals baked on the GPU for a whole map are the ones its tiles are given, up to its edges.</summary>
	[TestMethod]
	public void WholeMapsNormalsAreTheTiles()
	{
		WithTerrain( 0, ( scene, terrain ) =>
		{
			_ = Picture( scene, new Vector3( 15000, 15000, 14000 ), new Angles( 90, 0, 0 ) );
			var baked = new uint[Resolution * Resolution];
			terrain.NormalMap.GetPixels<uint>( (0, 0, Resolution, Resolution), 0, 0, baked, ImageFormat.RG1616 );

			var heights = new ushort[TerrainTiles.NormalHeights * TerrainTiles.NormalHeights];
			var normals = new uint[TerrainTiles.Samples * TerrainTiles.Samples];
			int steepest = 0;
			for ( int tile = 0; tile < 64; tile++ )
			{
				int left = tile % 8, top = tile / 8;
				TerrainTiles.Cut<ushort>( terrain.Storage.HeightMap, Resolution, 0, left, top, 1, heights );
				TerrainTiles.Normals( heights, Resolution, 0, left, top, Units / Height, normals );
				for ( int i = 0; i < normals.Length; i++ )
				{
					int x = left * TerrainTiles.Texels + i % TerrainTiles.Samples, y = top * TerrainTiles.Texels + i / TerrainTiles.Samples;
					if ( x >= Resolution || y >= Resolution ) continue;

					uint expected = normals[i], actual = baked[y * Resolution + x];
					Assert.AreEqual( expected & 0xFFFF, actual & 0xFFFF, 2.0, $"x at {x},{y}" );
					Assert.AreEqual( expected >> 16, actual >> 16, 2.0, $"y at {x},{y}" );
					steepest = Math.Max( steepest, Math.Abs( (int)(actual & 0xFFFF) - 32768 ) );
				}
			}

			Assert.IsTrue( steepest > 10000, $"{steepest}" );
		} );
	}

	static Color32[] Picture( Scene scene, Vector3 position, Angles look )
	{
		using var camera = new SceneCamera( "terrain" ) { World = scene.SceneWorld, FieldOfView = 70, ZFar = 200000, BackgroundColor = Color.Red, Position = position, Rotation = look };
		using var bitmap = new Bitmap( 640, 400 );
		for ( int i = 0; i < 30; i++ )
		{
			scene.GameTick();
			camera.RenderToBitmap( bitmap );
			System.Threading.Thread.Sleep( 5 );
		}

		return bitmap.GetPixels32();
	}

	/// <summary>Holes are drawn from tiles as from the whole map, down to one texel wide, from where a texel is a few pixels to one.</summary>
	[TestMethod]
	[DataRow( 12000 )]
	[DataRow( 24000 )]
	public void StreamedHolesAreTheWholeOnes( int height )
	{
		static TerrainStorage Holed()
		{
			// Strips on the texels coarser tiles leave out
			var storage = Storage();
			storage.Materials.Add( new TerrainMaterial() );
			int left = 101;
			foreach ( var width in new[] { 1, 1, 2, 3, 5 } )
			{
				for ( int y = 0; y < Resolution; y++ )
					for ( int x = left; x < left + width; x++ )
						storage.ControlMap[y * Resolution + x] = new CompactTerrainMaterial( 0 ) { IsHole = true }.Packed;
				left = left + width + 80 | 1;
			}

			storage.MapsChanged();
			return storage;
		}

		int Holes( int megabytes )
		{
			int holes = 0;
			WithTerrain( megabytes, ( scene, terrain ) =>
			{
				Assert.AreEqual( megabytes > 0, terrain._stream?.Surface is not null );
				_ = new SceneDirectionalLight( scene.SceneWorld, Rotation.From( 45, 30, 0 ), Color.White );
				holes = Picture( scene, new Vector3( 14000, 20000, height ), new Angles( 90, 0, 0 ) ).Count( p => p.r > 200 && p.g < 60 && p.b < 60 );
			}, Holed );
			return holes;
		}

		int whole = Holes( 0 ), streamed = Holes( 11 );
		Console.WriteLine( $"HOLES from {height}: {whole} pixels, streamed {streamed}" );
		Assert.IsTrue( whole > 1000, $"{whole}" );
		Assert.AreEqual( whole, streamed, whole * 0.05f );
	}

	/// <summary>Ground is drawn where a ray hits it and nowhere else, with regions apart from each other and before the terrain's object.</summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 5 )]
	public void GapsAreDrawnEmpty( int megabytes )
	{
		static TerrainStorage WithGaps()
		{
			var storage = new TerrainStorage { TerrainSize = TerrainRegion.Size * Units, TerrainHeight = Height };
			storage.AddRegion( new( -1, -1 ) );
			storage.AddRegion( new( 1, 0 ) );
			storage.AddRegion( new( 0, 1 ) );
			storage.Materials.Add( new TerrainMaterial() );
			for ( int y = 0; y < storage.Resolution; y++ )
				for ( int x = 0; x < storage.Resolution; x++ )
					storage.HeightMap[y * storage.Resolution + x] = (ushort)(20000 + 9000 * MathF.Sin( x * 0.021f ) * MathF.Cos( y * 0.017f ));

			storage.MapsChanged();
			var json = storage.SerializeForFile().ToJsonString();
			var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
			loaded.LoadFromJson( json );
			return loaded;
		}

		WithTerrain( megabytes, ( scene, terrain ) =>
		{
			Assert.AreEqual( megabytes > 0, terrain._stream is not null );
			_ = new SceneDirectionalLight( scene.SceneWorld, Rotation.From( 45, 30, 0 ), Color.White );
			foreach ( var (position, look) in new[] { (new Vector3( 9000, 9000, 60000 ), new Angles( 90, 0, 0 )), (new Vector3( -19000, -19000, 9000 ), new Angles( 20, 45, 0 )) } )
			{
				var picture = Picture( scene, position, look );
				using var camera = new SceneCamera( "rays" ) { World = scene.SceneWorld, FieldOfView = 70, ZFar = 200000, Position = position, Rotation = look, Size = new Vector2( 640, 400 ) };
				int ground = 0, wrong = 0;
				for ( int y = 2; y < 400; y += 5 )
				{
					for ( int x = 2; x < 640; x += 5 )
					{
						var ray = camera.GetRay( new Vector2( x + 0.5f, y + 0.5f ), new Vector2( 640, 400 ) );
						bool hit = terrain.RayIntersects( ray, 200000, out _ );
						var pixel = picture[y * 640 + x];
						bool drawn = !(pixel.r > 200 && pixel.g < 60 && pixel.b < 60);
						if ( hit ) ground++;
						if ( hit != drawn ) wrong++;
					}
				}

				Assert.IsTrue( ground is > 1500 and < 9000, $"{ground} of 10240 rays hit" );
				Assert.IsTrue( wrong < 80, $"{wrong} pixels from {position} aren't as their rays are" );
			}

			Assert.IsNotNull( terrain.Storage.Tiles );
		}, WithGaps );
	}

	/// <summary>A tile that can't be read leaves the coarser one over it, not what was in the last one read.</summary>
	[TestMethod]
	public void UnreadableTileLeavesTheOneOverIt()
	{
		const int level = 1, x = 1, y = 1;
		static TerrainStorage Damaged()
		{
			// It's in the first region, which has half as many tiles a side at each level
			var storage = Storage();
			var json = storage.SerializeForFile();
			var control = TerrainMapTiles<uint>.Write( new uint[TerrainRegion.Size * TerrainRegion.Size], TerrainRegion.Size );
			int tile = 4 * 4 + y * 2 + x, tiles = 4 * 4 + 2 * 2 + 1;
			var regions = BlobDataSerializer.ParseFile( storage.BinaryData );
			regions.Remove( Guid.Parse( (string)json["Maps"]["x0_y0"]["$blob"] ), out var region );
			int at = region.AsSpan().IndexOf( control ) + 8 + tiles * 4 + Enumerable.Range( 0, tile ).Sum( i => BitConverter.ToInt32( control, 8 + i * 4 ) );
			region[at] ^= 0xFF;

			// Under the id it was made with, all of the region would be refused
			var id = BlobDataSerializer.DeriveContentGuid( region );
			json["Maps"]["x0_y0"]["$blob"] = id.ToString();
			regions[id] = region;
			var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( regions.Select( r => (r.Key, r.Value) ) ) };
			loaded.LoadFromJson( json.ToJsonString() );
			Assert.IsNotNull( loaded.Tiles );
			return loaded;
		}

		WithTerrain( 5, ( scene, terrain ) =>
		{
			_ = Picture( scene, new Vector3( 15000, 15000, 14000 ), new Angles( 90, 0, 0 ) );
			var surface = terrain._stream.Surface;
			Assert.IsFalse( surface.IsLoaded( 8 * 8 + y * 4 + x ) );
			Assert.IsTrue( surface.IsLoaded( 8 * 8 + y * 4 + x - 1 ), "its neighbour, wanted when it is" );
			for ( int py = y * 2; py < y * 2 + 2; py++ )
				for ( int px = x * 2; px < x * 2 + 2; px++ )
					Assert.AreNotEqual( (uint)level, surface.Pages[py * 8 + px] & 15u );
		}, Damaged );
	}

	/// <summary>Reading a map's texture brings the whole ones back, with everything in them. Editing the maps doesn't, and shows in the tiles.</summary>
	[TestMethod]
	public void OnlyWhatNeedsTheWholeMapsGetsThem()
	{
		WithTerrain( 5, ( _, terrain ) =>
		{
			Assert.IsNotNull( terrain._stream );
			var map = terrain.HeightMap;
			Assert.IsNull( terrain._stream );
			Assert.AreEqual( Resolution, map.Width );

			var read = new ushort[Resolution * Resolution];
			map.GetPixels<ushort>( (0, 0, Resolution, Resolution), 0, 0, read, ImageFormat.R16 );
			CollectionAssert.AreEqual( terrain.Storage.HeightMap, read );
		} );

		WithTerrain( 5, ( _, terrain ) =>
		{
			// The coarsest tile has every 8th texel, and this is one
			const int x = 904, y = 8;
			terrain.Storage.HeightMap[y * Resolution + x] = 65535;
			terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, new RectInt( 0, 0, Resolution, Resolution ) );
			var tiles = terrain._stream.Heights;
			int coarsest = tiles.LoadedIn( new( x, y, 1, 1 ) ).Last();
			var (level, _, _) = tiles.Unpack( coarsest );
			Assert.AreEqual( 3, level );
			var (left, top) = tiles.SlotTexel( tiles.Slot( coarsest ) );
			var texel = new ushort[1];
			terrain._stream.HeightTexture.GetPixels<ushort>( (left + (x >> level), top + (y >> level), 1, 1), 0, 0, texel, ImageFormat.R16 );
			Assert.AreEqual( 65535, texel[0] );

			var read = new ushort[Resolution * Resolution];
			terrain.HeightMap.GetPixels<ushort>( (0, 0, Resolution, Resolution), 0, 0, read, ImageFormat.R16 );
			Assert.AreEqual( 65535, read[y * Resolution + x] );
		} );
	}
}
