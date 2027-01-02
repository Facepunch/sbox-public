using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Editor.TerrainEditor;
using Sandbox.Resources;

namespace SceneTests.Components;

[TestClass]
public class TerrainComponentTest
{
	[TestMethod]
	public void StoredMapUsesActualDataWhenCountIsStale()
	{
		var values = new uint[65536];
		values[0] = 123;
		values[^1] = uint.MaxValue;
		using var stream = new MemoryStream();
		using ( var deflate = new DeflateStream( stream, CompressionLevel.Optimal, leaveOpen: true ) )
			deflate.Write( MemoryMarshal.AsBytes( values.AsSpan() ) );

		var compressed = stream.ToArray();
		foreach ( var count in new[] { values.Length, 0, -1, int.MaxValue, values.Length - 1, values.Length + 1 } )
			CollectionAssert.AreEqual( values, TerrainStorage.DecompressMap<uint>( compressed, count ) );
	}

	/// <summary>
	/// An unavailable map blob leaves usable empty maps at the saved resolution.
	/// </summary>
	[TestMethod]
	public void MissingTerrainBlobUsesEmptyMaps()
	{
		var source = new TerrainStorage();
		source.SetResolution( 32 );
		source.HeightMap[0] = 123;

		var loaded = new TerrainStorage();
		loaded.LoadFromJson( source.Serialize().ToJsonString() );

		Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
		Assert.IsTrue( loaded.PostLoadInternal() );
		Assert.AreEqual( 32 * 32, loaded.HeightMap.Length );
		Assert.AreEqual( 32 * 32, loaded.ControlMap.Length );
		Assert.AreEqual( (ushort)0, loaded.HeightMap[0] );
	}

	/// <summary>
	/// Saving a setting must leave the original blob reference and sidecar recoverable.
	/// </summary>
	[TestMethod]
	public void MissingTerrainBlobProtectsSavedMaps()
	{
		var source = CreateSmallStorage();
		source.HeightMap[0] = 123;
		var json = source.Serialize().ToJsonString();
		var writer = new ResourceWriter();
		writer.SetDataBlock( Encoding.UTF8.GetBytes( json ) );
		var compiled = writer.ToArray();

		Directory.CreateDirectory( Path.Combine( ".source2", "temp" ) );
		var path = $".source2/temp/{Guid.NewGuid()}.terrain";

		try
		{
			File.WriteAllText( path, json );
			var loaded = new TerrainStorage();
			loaded.RegisterWeakResourceId( path );
			Assert.IsTrue( loaded.TryLoadFromData( compiled ) );
			Assert.IsTrue( loaded.PostLoadInternal() );
			Assert.AreEqual( (ushort)0, loaded.HeightMap[0] );
			loaded.TerrainHeight++;

			// It's the same ground each time
			Assert.IsTrue( loaded.PostReloadInternal() );
			var missing = loaded.MapsRevision;
			Assert.IsTrue( loaded.PostReloadInternal() );
			Assert.AreEqual( missing, loaded.MapsRevision );

			// The data was restored, but the editor hasn't reloaded it yet.
			File.WriteAllBytes( path + "_d", source.BinaryData );
			Assert.IsFalse( loaded.SaveToDisk( path, loaded.Serialize().ToJsonString() ) );
			Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
			Assert.AreEqual( json, File.ReadAllText( path ) );
			CollectionAssert.AreEqual( source.BinaryData, File.ReadAllBytes( path + "_d" ) );

			// What's been made from the flat ground isn't used for this
			var revision = loaded.MapsRevision;
			Assert.IsTrue( loaded.TryLoadFromData( compiled ) );
			Assert.IsTrue( loaded.PostReloadInternal() );
			Assert.AreEqual( (ushort)123, loaded.HeightMap[0] );
			Assert.AreNotEqual( revision, loaded.MapsRevision );
			Assert.IsFalse( loaded.TryLoadFromData( compiled ) );
			Assert.IsTrue( loaded.SaveToDisk( path, loaded.Serialize().ToJsonString() ) );
			CollectionAssert.AreEqual( new[] { $"{SourceData.FolderOf( path )}/x0_y0.bin" }, SourceData.Files( path ).ToArray() );
		}
		finally
		{
			File.Delete( path );
			File.Delete( path + "_d" );
			SourceData.Delete( path );
		}
	}

	/// <summary>
	/// Builds a small TerrainStorage for component tests: 64x64 heightmap, 6400 world
	/// units across (100 units per cell) and 1000 units of height range, so a raw
	/// height of ushort.MaxValue maps to exactly 1000 world units.
	/// </summary>
	static TerrainStorage CreateSmallStorage()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 64 );
		storage.TerrainSize = 6400.0f;
		storage.TerrainHeight = 1000.0f;
		return storage;
	}

	/// <summary>
	/// Raises the square vertex region [16..47] on both axes of a 64x64 heightmap to the
	/// maximum raw height. The region is symmetric so the result is identical regardless
	/// of row/column transposition.
	/// </summary>
	static void RaiseCenterPlateau( TerrainStorage storage )
	{
		for ( int row = 16; row < 48; row++ )
		{
			for ( int col = 16; col < 48; col++ )
			{
				storage.HeightMap[row * 64 + col] = ushort.MaxValue;
			}
		}
	}

	/// <summary>
	/// CompactTerrainMaterial packs base texture id (5 bits), overlay texture id (5 bits),
	/// blend factor (8 bits) and the hole flag (1 bit) into one uint: the packed value is
	/// bit-exact, a value round trips through the packed constructor, field writes clip to
	/// their bit width without disturbing neighboring fields, and material 0 packs to zero.
	/// </summary>
	[TestMethod]
	public void CompactMaterialBitPacking()
	{
		var material = new CompactTerrainMaterial( baseTextureId: 3, overlayTextureId: 5, blendFactor: 200, isHole: true );

		Assert.AreEqual( (byte)3, material.BaseTextureId );
		Assert.AreEqual( (byte)5, material.OverlayTextureId );
		Assert.AreEqual( (byte)200, material.BlendFactor );
		Assert.IsTrue( material.IsHole );
		Assert.AreEqual( 3u | (5u << 5) | (200u << 10) | (1u << 18), material.Packed, "Packed layout is base|overlay<<5|blend<<10|hole<<18" );

		var unpacked = new CompactTerrainMaterial( material.Packed );
		Assert.AreEqual( (byte)3, unpacked.BaseTextureId, "Packed value should round trip" );
		Assert.AreEqual( (byte)5, unpacked.OverlayTextureId );
		Assert.AreEqual( (byte)200, unpacked.BlendFactor );
		Assert.IsTrue( unpacked.IsHole );

		unpacked.BaseTextureId = 255;
		Assert.AreEqual( (byte)31, unpacked.BaseTextureId, "Base texture id is 5 bits, writes clip to 31" );
		Assert.AreEqual( (byte)5, unpacked.OverlayTextureId, "Writing one field should not disturb the others" );
		Assert.IsTrue( unpacked.IsHole );

		Assert.AreEqual( 0u, new CompactTerrainMaterial( 0 ).Packed, "Material 0 packs to zero" );
	}

	/// <summary>
	/// A programmatically created TerrainStorage starts as a 512 resolution terrain that is
	/// 20000 units across and 10000 units tall, with full-size height and control maps -
	/// the control map filled with packed material 0 (zero) and no materials. SetResolution
	/// reallocates both maps to the new square size.
	/// </summary>
	[TestMethod]
	public void StorageDefaultsAndResolution()
	{
		var storage = new TerrainStorage();

		Assert.AreEqual( 512, storage.Resolution, "Default resolution is pinned" );
		Assert.AreEqual( 20000.0f, storage.TerrainSize );
		Assert.AreEqual( 10000.0f, storage.TerrainHeight );
		Assert.AreEqual( 512 * 512, storage.HeightMap.Length );
		Assert.AreEqual( 512 * 512, storage.ControlMap.Length );
		Assert.AreEqual( (ushort)0, storage.HeightMap[0], "Heights start flat at zero" );
		Assert.AreEqual( 0u, storage.ControlMap[0], "Control map starts as packed material 0" );
		Assert.AreEqual( 0, storage.Materials.Count, "No materials by default" );
		Assert.IsNotNull( storage.MaterialSettings );
		Assert.IsTrue( storage.MaterialSettings.HeightBlendEnabled, "Height blending defaults on" );
		Assert.AreEqual( 0.87f, storage.MaterialSettings.HeightBlendSharpness, 0.001f );

		storage.SetResolution( 64 );

		Assert.AreEqual( 64, storage.Resolution );
		Assert.AreEqual( 64 * 64, storage.HeightMap.Length, "SetResolution reallocates the height map" );
		Assert.AreEqual( 64 * 64, storage.ControlMap.Length, "SetResolution reallocates the control map" );
	}

	/// <summary>
	/// TerrainMaterialSettings raises OnChanged only when a property actually changes
	/// value - writing the current value back is silent for the bool, the float and
	/// the sampler state.
	/// </summary>
	[TestMethod]
	public void StorageMaterialSettingsChangeEvents()
	{
		var storage = new TerrainStorage();
		var changes = 0;
		storage.MaterialSettings.OnChanged += () => changes++;

		storage.MaterialSettings.HeightBlendEnabled = true;
		Assert.AreEqual( 0, changes, "Writing the same bool value should not notify" );

		storage.MaterialSettings.HeightBlendEnabled = false;
		Assert.AreEqual( 1, changes, "Changing the bool should notify" );

		storage.MaterialSettings.HeightBlendSharpness = 0.87f;
		Assert.AreEqual( 1, changes, "Writing the same float value should not notify" );

		storage.MaterialSettings.HeightBlendSharpness = 0.25f;
		Assert.AreEqual( 2, changes, "Changing the float should notify" );
	}

	/// <summary>
	/// A programmatic TerrainMaterial has pinned defaults - the default source images, unit
	/// scales and no surface. NoTiling is the only flag source, HasHeightTexture flips once
	/// the height image differs from the default, and the materials list on the storage is
	/// plain in-memory state.
	/// </summary>
	[TestMethod]
	public void StorageMaterialsListState()
	{
		var storage = new TerrainStorage();
		var material = new TerrainMaterial();

		Assert.AreEqual( "materials/default/default_color.tga", material.AlbedoImage, "Default albedo image is pinned" );
		Assert.AreEqual( 1.0f, material.UVScale );
		Assert.AreEqual( 0.0f, material.Metalness );
		Assert.AreEqual( 1.0f, material.NormalStrength );
		Assert.AreEqual( 1.0f, material.HeightBlendStrength );
		Assert.AreEqual( 0.0f, material.DisplacementScale );
		Assert.IsFalse( material.NoTiling );
		Assert.AreEqual( TerrainFlags.None, material.Flags );
		Assert.IsFalse( material.HasHeightTexture, "The default height image does not count as a height texture" );
		Assert.IsNull( material.Surface );
		Assert.IsNull( material.BCRTexture, "Generated textures only exist for materials loaded from disk" );
		Assert.IsNull( material.NHOTexture );

		material.NoTiling = true;
		Assert.AreEqual( TerrainFlags.NoTile, material.Flags, "NoTiling maps onto the NoTile flag" );

		material.HeightImage = "materials/custom/height.tga";
		Assert.IsTrue( material.HasHeightTexture, "A non-default height image enables displacement" );

		storage.Materials.Add( material );
		Assert.AreEqual( 1, storage.Materials.Count );
		Assert.AreSame( material, storage.Materials[0] );
	}

	/// <summary>
	/// TerrainStorage uses its own save format: the height and control maps serialize into
	/// a binary blob sidecar (BinaryData) referenced from the JSON by a $blob guid, while
	/// the scalar settings live in the JSON. Serialize + LoadFromJson with the captured
	/// blob bytes reproduces resolution, sizes, settings and bit-exact map contents.
	/// </summary>
	[TestMethod]
	public void StorageBlobSerializationRoundTrip()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 32 );
		storage.TerrainSize = 4321.0f;
		storage.TerrainHeight = 765.0f;
		storage.MaterialSettings.HeightBlendEnabled = false;
		storage.MaterialSettings.HeightBlendSharpness = 0.25f;

		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = (ushort)((i * 7) % 65536);
			storage.ControlMap[i] = (uint)(i * 13);
		}

		var json = storage.Serialize().ToJsonString();
		var blob = storage.BinaryData;

		Assert.IsNotNull( blob, "Serializing should capture the maps into binary blob data" );
		Assert.IsTrue( blob.Length > 0 );
		Assert.IsTrue( json.Contains( "$blob" ), "The JSON should reference the maps by blob guid" );

		var loaded = new TerrainStorage();
		loaded.BinaryData = blob;
		loaded.LoadFromJson( json );

		Assert.AreEqual( 32, loaded.Resolution );
		Assert.AreEqual( 4321.0f, loaded.TerrainSize );
		Assert.AreEqual( 765.0f, loaded.TerrainHeight );
		Assert.IsFalse( loaded.MaterialSettings.HeightBlendEnabled );
		Assert.AreEqual( 0.25f, loaded.MaterialSettings.HeightBlendSharpness, 0.001f );
		Assert.AreEqual( 0, loaded.Materials.Count );
		Assert.IsTrue( loaded.HeightMap.SequenceEqual( storage.HeightMap ), "Height map should round trip bit-exact through the blob" );
		Assert.IsTrue( loaded.ControlMap.SequenceEqual( storage.ControlMap ), "Control map should round trip bit-exact through the blob" );
	}

	/// <summary>
	/// Loaded maps stay compressed until first read, and an untouched storage saves the bytes it was
	/// loaded from. Reading and editing a map after load must still be what gets saved.
	/// </summary>
	[TestMethod]
	public void LoadedStorageSavesUntouchedMapsAsIsAndEditedMapsAsEdited()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 32 );
		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = (ushort)((i * 7) % 65536);
			storage.ControlMap[i] = (uint)(i * 13);
		}

		var json = storage.Serialize().ToJsonString();
		var blob = storage.BinaryData;

		static TerrainStorage Load( string j, byte[] b )
		{
			var loaded = new TerrainStorage();
			loaded.BinaryData = b;
			loaded.LoadFromJson( j );
			return loaded;
		}

		var untouched = Load( json, blob );
		Assert.AreEqual( 32, untouched.Resolution, "Loading keeps the stored resolution" );
		var untouchedJson = untouched.Serialize().ToJsonString();
		CollectionAssert.AreEqual( blob, untouched.BinaryData, "An untouched storage saves the same blob" );

		var edited = Load( json, blob );
		edited.HeightMap[5] = 12345;
		edited.ControlMap[6] = 54321;
		var editedJson = edited.Serialize().ToJsonString();
		var reloaded = Load( editedJson, edited.BinaryData );

		Assert.AreEqual( 12345, reloaded.HeightMap[5], "A height edit after load is saved" );
		Assert.AreEqual( 54321u, reloaded.ControlMap[6], "A control edit after load is saved" );
		Assert.AreEqual( storage.HeightMap[4], reloaded.HeightMap[4] );
		Assert.AreEqual( untouchedJson, json, "Untouched settings serialize the same" );
	}

	// A terrain read back from what it was saved as, with its maps still stored
	static TerrainStorage Reload( TerrainStorage storage, bool forFile = true )
	{
		var json = (forFile ? storage.SerializeForFile() : storage.Serialize()).ToJsonString();
		var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
		loaded.LoadFromJson( json );
		return loaded;
	}

	static string[] Names( TerrainStorage storage ) => [.. storage.Materials.Select( x => Path.GetFileNameWithoutExtension( x.ResourcePath ) )];
	static string[] Ids( TerrainStorage storage ) => [.. storage.SerializeForFile()["Maps"].AsObject().Select( x => $"{x.Key} {x.Value["$blob"]}" )];

	// Materials called a, b, c and d, for as long as a test takes
	sealed class NamedMaterials : IDisposable
	{
		readonly TerrainMaterial[] _all = [.. "abcd".Select( x => Make( $"merged/{x}.tmat" ) )];

		static TerrainMaterial Make( string path )
		{
			var material = new TerrainMaterial();
			material.RegisterWeakResourceId( path );
			return material;
		}

		public TerrainMaterial this[char name] => _all[name - 'a'];

		public void Dispose()
		{
			foreach ( var material in _all ) material.DestroyInternal();
		}

		// Two regions of a, each with a texel of b that c covers some of
		public TerrainStorage Painted()
		{
			var storage = new TerrainStorage();
			storage.AddRegion( new( 1, 0 ) );
			storage.Materials.AddRange( _all[..3] );
			storage.Write( new RectInt( 9, 9, 1, 1 ), [new CompactTerrainMaterial( 1, 2, 100 ).Packed] );
			storage.Write( new RectInt( TerrainRegion.Size + 9, 9, 1, 1 ), [new CompactTerrainMaterial( 1, 2, 100, true ).Packed] );
			storage.MapsChanged();
			return Reload( storage );
		}
	}

	/// <summary>
	/// Two people can change the same terrain in source control, one its materials and the other its paint. Files have materials by their place in
	/// the list, so what each region was painted with is stored too, and the paint has the same ones after they're merged.
	/// </summary>
	[TestMethod]
	[DataRow( "abc", "bc 100" )]
	[DataRow( "abcd", "bc 100" )] // one added after them
	[DataRow( "cab", "bc 100" )] // in another order
	[DataRow( "dabc", "bc 100" )] // one added before them
	[DataRow( "bc", "bc 100" )] // one removed that isn't used here
	[DataRow( "ac", "cc 0" )] // one removed that is
	[DataRow( "ab", "bb 0" )] // the one on top removed
	[DataRow( "a", "aa 0" )] // both removed
	[DataRow( "adc", "dc 100" )] // one replaced
	[DataRow( "abbc", "bc 100" )] // one there twice
	public void MergedPaintKeepsItsMaterials( string list, string expected )
	{
		using var materials = new NamedMaterials();
		var painted = materials.Painted();
		var ids = Ids( painted );
		var json = painted.SerializeForFile();
		json["Materials"] = new JsonArray( [.. list.Select( x => (JsonNode)$"merged/{x}.tmat" )] );

		TerrainStorage Load()
		{
			var loaded = new TerrainStorage { BinaryData = painted.BinaryData };
			loaded.LoadFromJson( json.ToJsonString() );
			return loaded;
		}

		var embedded = new TerrainStorage();
		using ( BlobDataSerializer.LoadFromMemory( painted.BinaryData ) )
			embedded.DeserializeEmbedded( json.DeepClone().AsObject() );

		foreach ( var storage in new[] { Load(), embedded, Reload( Load() ), Reload( Load(), forFile: false ), Reload( Reload( Load() ) ) } )
		{
			var names = Names( storage );
			Assert.AreEqual( list, string.Concat( names ) );
			foreach ( var (x, isHole) in new[] { (9, false), (TerrainRegion.Size + 9, true) } )
			{
				var texel = storage.ControlAt( x, 9 );
				Assert.AreEqual( expected, $"{names[texel.BaseTextureId]}{names[texel.OverlayTextureId]} {texel.BlendFactor}" );
				Assert.AreEqual( isHole, texel.IsHole );
			}

			Assert.AreEqual( list.Contains( 'a' ) ? "a" : "b", names[storage.ControlAt( 10, 9 ).BaseTextureId] );
		}

		// If it's had to change, it's stored again and what's been baked from it isn't used
		var merged = Load();
		bool same = list is "abc" or "abcd" or "adc";
		Assert.AreEqual( same, merged.MapsContentId != Guid.Empty );
		Assert.AreEqual( same && list != "adc" ? 2 : 0, ids.Intersect( Ids( merged ) ).Count() );
	}

	/// <summary>
	/// Texels can only have the first 32 materials. A merge can make a list that's longer than either was, and then paint of any past those is kept
	/// until there's room for it.
	/// </summary>
	[TestMethod]
	public void PaintIsKeptWhenAMergeHasTooManyMaterials()
	{
		using var materials = new NamedMaterials();
		var painted = materials.Painted();
		painted.Write( new RectInt( TerrainRegion.Size + 9, 9, 1, 1 ), [0u] );
		painted.MapsChanged();
		var ids = Ids( painted );
		var json = painted.SerializeForFile();

		TerrainStorage Load( TerrainStorage from, int others )
		{
			json["Materials"] = new JsonArray( [.. Enumerable.Range( 0, others ).Select( x => (JsonNode)$"merged/other{x}.tmat" ), "merged/a.tmat", "merged/b.tmat", "merged/c.tmat"] );
			var loaded = new TerrainStorage { BinaryData = from.BinaryData };
			loaded.LoadFromJson( json.ToJsonString() );
			return loaded;
		}

		var loaded = Load( painted, 29 );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( new CompactTerrainMaterial( 30, 31, 100 ).Packed, loaded.ControlAt( 9, 9 ).Packed );

		// Now there's no room for c, which only one of the regions has
		loaded = Load( painted, 30 );
		Assert.IsFalse( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
		Assert.AreEqual( 30, loaded.ControlAt( TerrainRegion.Size + 9, 9 ).BaseTextureId );
		CollectionAssert.AreEqual( new[] { ids[0] }, ids.Intersect( Ids( loaded ) ).ToArray() );

		// Nor for any of them. They're the same data wherever it's saved, and there again once there's room
		loaded = Load( painted, 32 );
		CollectionAssert.AreEqual( ids, Ids( loaded ) );
		Assert.IsTrue( TerrainMaps.CanSave( loaded ) );
		loaded.SerializeForFile();
		loaded = Load( loaded, 4 );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( new CompactTerrainMaterial( 5, 6, 100 ).Packed, loaded.ControlAt( 9, 9 ).Packed );
	}

	/// <summary>A terrain with too many materials can have some removed and be saved, which is how its paint comes back.</summary>
	[TestMethod]
	public void RemovingMaterialsBringsPaintBack()
	{
		using var materials = new NamedMaterials();
		var painted = materials.Painted();
		var json = painted.SerializeForFile();
		json["Materials"] = new JsonArray( [.. Enumerable.Range( 0, 32 ).Select( x => (JsonNode)$"merged/other{x}.tmat" ), "merged/a.tmat", "merged/b.tmat", "merged/c.tmat"] );

		var folder = Directory.CreateTempSubdirectory( "terrain" ).FullName;
		try
		{
			var path = Path.Combine( folder, "test.terrain" );
			SourceData.Write( path, json.ToJsonString(), painted.BinaryData );
			TerrainStorage Open()
			{
				var text = File.ReadAllText( path );
				var opened = new TerrainStorage { BinaryData = SourceData.Read( path, text ) };
				opened.LoadFromJson( text );
				return opened;
			}

			// Saving it changes none of its data
			var storage = Open();
			Assert.IsFalse( TerrainMaps.IsComplete( storage ) );
			var files = SourceData.Files( path ).ToDictionary( x => x, File.ReadAllBytes );
			Assert.AreEqual( 2, files.Count );
			Assert.IsTrue( storage.SaveToDisk( path, storage.SerializeForFile().ToJsonString() ) );
			CollectionAssert.AreEqual( files.Keys, SourceData.Files( path ).ToArray() );
			foreach ( var (file, data) in files ) CollectionAssert.AreEqual( data, File.ReadAllBytes( file ) );

			storage = Open();
			for ( int i = 0; i < 30; i++ )
			{
				TerrainMaps.Set( storage, control: TerrainMaps.RemapMaterials( TerrainMaps.Control( storage ), TerrainMaps.IndicesWithout( storage.Materials.Count, 0 ) ) );
				storage.Materials.RemoveAt( 0 );
			}

			Assert.IsTrue( storage.SaveToDisk( path, storage.SerializeForFile().ToJsonString() ) );
			storage = Open();
			Assert.IsTrue( TerrainMaps.IsComplete( storage ) );
			Assert.AreEqual( 5, storage.Materials.Count );
			Assert.AreEqual( new CompactTerrainMaterial( 3, 4, 100 ).Packed, storage.ControlAt( 9, 9 ).Packed );
			Assert.AreEqual( new CompactTerrainMaterial( 3, 4, 100, true ).Packed, storage.ControlAt( TerrainRegion.Size + 9, 9 ).Packed );
			Assert.AreEqual( 2, storage.ControlAt( 10, 9 ).BaseTextureId );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>Moving materials that a region doesn't show doesn't store it again, so it doesn't clash with paint from someone else.</summary>
	[TestMethod]
	public void MovingUnusedMaterialsLeavesPaintAlone()
	{
		using var materials = new NamedMaterials();
		var storage = materials.Painted();
		storage.Write( new RectInt( TerrainRegion.Size + 9, 9, 1, 1 ), [0u] );
		storage.MapsChanged();
		var ids = Ids( storage );

		TerrainMaps.Set( storage, control: TerrainMaps.RemapMaterials( TerrainMaps.Control( storage ), [0, 2, 1] ) );
		(storage.Materials[1], storage.Materials[2]) = (storage.Materials[2], storage.Materials[1]);
		CollectionAssert.AreEqual( new[] { ids[1] }, ids.Intersect( Ids( storage ) ).ToArray() );

		var loaded = Reload( storage );
		Assert.AreEqual( new CompactTerrainMaterial( 2, 1, 100 ).Packed, loaded.ControlAt( 9, 9 ).Packed );
		CollectionAssert.AreEqual( Ids( storage ), Ids( loaded ) );
		Assert.AreEqual( storage.MapsContentId, loaded.MapsContentId );

		// It can have what's been moved painted on it after
		loaded.Write( new RectInt( TerrainRegion.Size + 9, 9, 1, 1 ), [2u] );
		loaded.MapsChanged();
		Assert.AreEqual( "b", Names( Reload( loaded ) )[Reload( loaded ).ControlAt( TerrainRegion.Size + 9, 9 ).BaseTextureId] );
	}

	/// <summary>
	/// While a terrain's open, its paint is of what's at each place in the list, whatever changes that. Saving stores what those are now, and what
	/// hasn't changed isn't stored again.
	/// </summary>
	[TestMethod]
	public void PaintIsStoredWithWhatItsMaterialsAreNow()
	{
		using var materials = new NamedMaterials();
		var storage = materials.Painted();
		var ids = Ids( storage );
		CollectionAssert.AreEqual( ids, Ids( storage ) );
		CollectionAssert.AreEqual( ids, Ids( Reload( storage, forFile: false ) ), "a copy has the same data" );

		// One that can't be found doesn't matter
		storage.Materials[1] = null;
		CollectionAssert.AreEqual( ids, Ids( storage ) );

		// Nor does one that's been replaced, to whoever joins a game. It's saved, so it can still be found when someone else moves it
		storage.Materials[1] = materials['d'];
		var copy = Reload( storage, forFile: false );
		Assert.AreEqual( new CompactTerrainMaterial( 1, 2, 100 ).Packed, copy.ControlAt( 9, 9 ).Packed );
		CollectionAssert.AreEqual( storage.Serialize()["Maps"].AsObject().Select( x => $"{x.Key} {x.Value["$blob"]}" ).ToArray(), ids );
		Assert.AreEqual( 0, ids.Intersect( Ids( storage ) ).Count() );
		var merged = storage.SerializeForFile();
		merged["Materials"] = new JsonArray( "merged/c.tmat", "merged/a.tmat", "merged/d.tmat" );
		copy = new TerrainStorage { BinaryData = storage.BinaryData };
		copy.LoadFromJson( merged.ToJsonString() );
		Assert.AreEqual( new CompactTerrainMaterial( 2, 0, 100 ).Packed, copy.ControlAt( 9, 9 ).Packed );
		storage.Materials[1] = materials['b'];
		CollectionAssert.AreEqual( ids, Ids( storage ) );

		// Another after them doesn't matter
		storage.Materials.Add( materials['d'] );
		CollectionAssert.AreEqual( ids, Ids( storage ) );

		// Painting one region only stores that
		var before = new TerrainSnapshot( storage );
		storage.Write( new RectInt( 20, 20, 1, 1 ), [new CompactTerrainMaterial( 3 ).Packed] );
		storage.MapsChanged();
		var after = new TerrainSnapshot( storage );
		var painted = Ids( storage );
		CollectionAssert.AreEqual( new[] { ids[1] }, ids.Intersect( painted ).ToArray() );
		Assert.AreEqual( 3, Reload( storage ).ControlAt( 20, 20 ).BaseTextureId );

		// It's the same ground now that it's stored, to undo and to look at
		var stored = new TerrainSnapshot( storage );
		Assert.IsTrue( after.IsSame( stored ) );
		Assert.AreEqual( 0, stored.Changed( after ).Value.Width );
		Assert.IsTrue( before.Restore( storage, after ) );
		Assert.AreEqual( 0u, storage.ControlAt( 20, 20 ).Packed );
		CollectionAssert.AreEqual( ids, Ids( storage ) );
		Assert.IsTrue( after.Restore( storage, before ) );
		CollectionAssert.AreEqual( painted, Ids( storage ) );

		// A script can change the list without the paint. It looks different then, and goes on looking that way
		int revision = storage.MapsRevision;
		(storage.Materials[1], storage.Materials[2]) = (storage.Materials[2], storage.Materials[1]);
		Assert.AreEqual( 0, painted.Intersect( Ids( storage ) ).Count() );
		Assert.AreEqual( revision, storage.MapsRevision, "saving isn't a change" );
		var loaded = Reload( storage );
		Assert.AreEqual( new CompactTerrainMaterial( 1, 2, 100 ).Packed, loaded.ControlAt( 9, 9 ).Packed );
		Assert.AreEqual( "acbd", string.Concat( Names( loaded ) ) );

		// Nor does emptying it change the paint
		storage.Materials.Clear();
		loaded = Reload( storage );
		Assert.AreEqual( new CompactTerrainMaterial( 1, 2, 100 ).Packed, loaded.ControlAt( 9, 9 ).Packed );
		Assert.AreEqual( 0, loaded.Materials.Count );
	}

	/// <summary>A material that's been moved to another file is the same one. A copy of it can have its id, but isn't.</summary>
	[TestMethod]
	public void MaterialsAreFoundByPathAndId()
	{
		static TerrainMaterialNames Named( params (string Path, int Id)[] names ) => TerrainMaterialNames.Of( new JsonArray( [.. names.Select( x =>
			x.Id == 0 ? (JsonNode)x.Path : new JsonObject { ["Id"] = new Guid( x.Id, 0, 0, new byte[8] ), ["Path"] = x.Path } )] ) );

		static string Places( int[] indices ) => string.Join( ' ', indices ?? [] );

		var painted = Named( ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 0) );
		Assert.IsNull( painted.IndicesIn( painted ) );
		Assert.IsNull( painted.IndicesIn( TerrainMaterialNames.Read( painted.ToBytes() ) ) );
		Assert.IsNull( painted.IndicesIn( Named( ("moved/a.tmat", 1), ("B.tmat_c", 0), ("c.tmat", 3), ("d.tmat", 4) ) ) );
		Assert.AreEqual( "0 1 -1", Places( painted.IndicesIn( Named( ("a.tmat", 1), ("b.tmat", 2) ) ) ) );
		Assert.AreEqual( "2 1 0", Places( painted.IndicesIn( Named( ("c.tmat", 0), ("b.tmat", 0), ("moved/a.tmat", 1) ) ) ) );
		Assert.AreEqual( "1 2 3", Places( painted.IndicesIn( Named( ("copy.tmat", 1), ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 0) ) ) ) );
		Assert.IsNull( TerrainMaterialNames.Of( new JsonArray() ) );

		// Something else can have the path of one that's been moved, and a copy isn't the one that it's of once that's gone
		var copied = Named( ("a.tmat", 1), ("b.tmat", 2), ("copy.tmat", 2) );
		Assert.IsNull( copied.IndicesIn( Named( ("a.tmat", 1), ("moved/b.tmat", 2), ("copy.tmat", 2), ("b.tmat", 4) ) ) );
		Assert.AreEqual( "0 3 2", Places( copied.IndicesIn( Named( ("a.tmat", 1), ("b.tmat", 4), ("copy.tmat", 2), ("moved/b.tmat", 2) ) ) ) );
		Assert.AreEqual( "0 -1 1", Places( copied.IndicesIn( Named( ("a.tmat", 1), ("copy.tmat", 2) ) ) ) );
		Assert.AreEqual( "2 1 0", Places( copied.IndicesIn( Named( ("copy.tmat", 2), ("b.tmat", 2), ("a.tmat", 1) ) ) ) );

		// Old lists only have paths, which something else can have now
		Assert.AreEqual( "1", Places( Named( ("a.tmat", 1) ).IndicesIn( Named( ("a.tmat", 0), ("moved/a.tmat", 1) ) ) ) );

		// One that's been replaced is next to what it was next to, unless that's one of the others
		var four = Named( ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 3), ("d.tmat", 4) );
		Assert.AreEqual( "0 -1 1 2", Places( four.IndicesIn( Named( ("a.tmat", 1), ("c.tmat", 3), ("new.tmat", 5) ) ) ) );
		Assert.AreEqual( "1 2 3 0", Places( four.IndicesIn( Named( ("d.tmat", 4), ("new.tmat", 5), ("b.tmat", 2), ("c.tmat", 3) ) ) ) );
		Assert.AreEqual( "0 -1 1 2", Places( four.IndicesIn( Named( ("a.tmat", 1), ("c.tmat", 3), ("d.tmat", 4), ("new.tmat", 5) ) ) ) );

		// Several can have been, whichever of them some ground shows. They only share one if there are fewer new ones
		var five = Named( ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 3), ("d.tmat", 4), ("e.tmat", 5) );
		Assert.AreEqual( "0 1 3 4 2", Places( five.IndicesIn( Named( ("a.tmat", 1), ("x.tmat", 6), ("e.tmat", 5), ("y.tmat", 7), ("d.tmat", 4) ) ) ) );
		Assert.AreEqual( "0 1 4 3 2", Places( five.IndicesIn( Named( ("a.tmat", 1), ("x.tmat", 6), ("e.tmat", 5), ("d.tmat", 4), ("y.tmat", 7) ) ) ) );
		Assert.AreEqual( "0 1 1 3 2", Places( five.IndicesIn( Named( ("a.tmat", 1), ("x.tmat", 6), ("e.tmat", 5), ("d.tmat", 4) ) ) ) );
		var six = Named( ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 3), ("d.tmat", 4), ("e.tmat", 5), ("f.tmat", 6) );
		foreach ( var its in new[] { six, six.UsedBy( [2u] ), six.UsedBy( [3u] ), six.UsedBy( [2u, 3u] ) } )
		{
			Assert.AreEqual( "0 2 3 4 5 1", Places( its.IndicesIn( Named( ("a.tmat", 1), ("f.tmat", 6), ("b.tmat", 2), ("y.tmat", 7), ("z.tmat", 8), ("e.tmat", 5) ) ) ) );
			Assert.AreEqual( "0 1 2 2 3 4", Places( its.IndicesIn( Named( ("a.tmat", 1), ("b.tmat", 2), ("y.tmat", 7), ("e.tmat", 5), ("f.tmat", 6) ) ) ?? [0, 1, 2, 2, 3, 4] ) );
			Assert.AreEqual( "5 4 2 3 1 0", Places( its.IndicesIn( Named( ("f.tmat", 6), ("e.tmat", 5), ("y.tmat", 7), ("z.tmat", 8), ("b.tmat", 2), ("a.tmat", 1) ) ) ?? [5, 4, 2, 3, 1, 0] ) );
			Assert.AreEqual( "1 2 3 4 5 0", Places( its.IndicesIn( Named( ("f.tmat", 6), ("x.tmat", 7), ("b.tmat", 2), ("c.tmat", 3), ("d.tmat", 4), ("e.tmat", 5) ) ) ) );
		}

		// Ground is stored again with the names it needs to be found by, and only then
		Assert.IsTrue( four.AreNamedAsIn( Named( ("a.tmat", 1), ("moved/b.tmat", 2), ("", 0) ) ) );
		Assert.IsFalse( four.AreNamedAsIn( Named( ("a.tmat", 1), ("moved/b.tmat", 2), ("copy.tmat", 2) ) ) );
		Assert.IsFalse( four.AreNamedAsIn( Named( ("a.tmat", 1), ("new.tmat", 5) ) ) );
		Assert.IsFalse( four.AreNamedAsIn( Named( ("a.tmat", 5) ) ) );
		Assert.IsFalse( four.AreNamedAsIn( Named( ("a.tmat", 1), ("b.tmat", 2), ("c.tmat", 3), ("d.tmat", 4), ("new.tmat", 5) ) ) );
		Assert.IsTrue( four.UsedBy( [0u] ).AreNamedAsIn( Named( ("a.tmat", 1), ("new.tmat", 5) ) ) );

		// Where the ones that nothing shows are doesn't matter
		var used = copied.UsedBy( [new CompactTerrainMaterial( 0, 1, 1 ).Packed, new CompactTerrainMaterial( 0, 2 ).Packed] );
		Assert.IsNull( used.IndicesIn( Named( ("a.tmat", 1), ("b.tmat", 2) ) ) );
		Assert.IsNull( TerrainMaterialNames.Read( used.ToBytes() ).IndicesIn( Named( ("a.tmat", 1), ("b.tmat", 2) ) ) );
		Assert.AreEqual( "1 0 -1", Places( used.IndicesIn( Named( ("b.tmat", 2), ("a.tmat", 1) ) ) ) );
		Assert.IsNull( TerrainMaterialNames.Of( (JsonNode)null ) );

		// Files have them like this, so it can't change
		CollectionAssert.AreEqual( new byte[] { 5, 0, 0, 0, 2, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6, 0, 0, 0, (byte)'a', (byte)'.', (byte)'t', (byte)'m', (byte)'a', (byte)'t',
			0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Named( ("a.tmat", 7), ("", 0) ).UsedBy( [new CompactTerrainMaterial( 0, 2, 1 ).Packed] ).ToBytes() );

		// Whatever else is in a list, it's a material that can't be named
		var odd = TerrainMaterialNames.Of( JsonNode.Parse( """[5, null, { "Id": 5, "Path": [] }, "c.tmat", { "$compiler": "embed" }]""" ) );
		Assert.AreEqual( "0 1 3", Places( painted.IndicesIn( odd ) ) );
		var unknown = TerrainMaterialNames.Of( JsonNode.Parse( "[null, null, null]" ) );
		Assert.IsNull( painted.IndicesIn( unknown ) );
		Assert.IsNull( unknown.IndicesIn( painted ) );
	}

	/// <summary>
	/// However a list has been changed, paint of two materials isn't made the same while something new isn't used for either, as nothing can tell it
	/// apart again. Those that are still there are found, and nothing else is taken for one.
	/// </summary>
	[TestMethod]
	public void ReplacedMaterialsStayApart()
	{
		static TerrainMaterialNames Named( IEnumerable<int> ids ) => TerrainMaterialNames.Of( new JsonArray( [.. ids.Select( x => (JsonNode)new JsonObject { ["Id"] = new Guid( x, 0, 0, new byte[8] ), ["Path"] = $"{x}.tmat" } )] ) );

		static IEnumerable<int[]> Orders( int[] from, int length ) => length == 0 ? [[]] : from.SelectMany( x => Orders( [.. from.Where( y => y != x )], length - 1 ).Select( y => (int[])[x, .. y] ) );

		int[] had = [1, 2, 3, 4, 5];
		var names = Named( had );
		var part = names.UsedBy( [2u, 3u] );
		foreach ( var has in Enumerable.Range( 2, 4 ).SelectMany( x => Orders( [1, 2, 3, 4, 5, 6, 7, 8], x ) ) )
		{
			var list = Named( has );
			var places = names.IndicesIn( list ) ?? [.. had.Select( x => x - 1 )];
			var which = $"{string.Join( ' ', has )}: {string.Join( ' ', places )}";
			if ( part.IndicesIn( list ) is { } same ) CollectionAssert.AreEqual( places, same, which );
			for ( int i = 0; i < had.Length; i++ )
			{
				int place = Array.IndexOf( has, had[i] );
				Assert.IsTrue( place >= 0 ? places[i] == place : places[i] < 0 || has[places[i]] > 5, which );
			}

			var replaced = places.Where( x => x >= 0 ).ToArray();
			bool isAllUsed = has.Index().All( x => x.Item <= 5 || replaced.Contains( x.Index ) );
			Assert.IsTrue( isAllUsed || replaced.Distinct().Count() == replaced.Length, which );
		}
	}

	/// <summary>
	/// A scene has the size its terrain had when it was saved. Another can have changed a terrain that's in a file of its own since then, so opening
	/// one doesn't change that back. Undoing a change to it does.
	/// </summary>
	[TestMethod]
	public void OpeningASceneKeepsTheSizeOfATerrainFile()
	{
		var storage = CreateSmallStorage();
		storage.RegisterWeakResourceId( "merged/shared.terrain" );
		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();
			var go = scene.CreateObject();
			var terrain = go.Components.Create<Terrain>( false );
			terrain.Storage = storage;
			var (saved, before) = (go.Serialize(), terrain.Serialize().AsObject());

			terrain.TerrainSize = 9000;
			terrain.TerrainHeight = 2000;
			go.DestroyImmediate();

			var other = scene.CreateObject();
			other.Deserialize( saved );
			var opened = other.Components.Get<Terrain>( true );
			Assert.AreSame( storage, opened.Storage );
			Assert.AreEqual( (9000.0f, 2000.0f), (storage.TerrainSize, storage.TerrainHeight) );
			Assert.AreEqual( (9000.0f, 2000.0f), (opened.TerrainSize, opened.TerrainHeight) );

			opened.DeserializeImmediately( before );
			Assert.AreEqual( (6400.0f, 1000.0f), (storage.TerrainSize, storage.TerrainHeight) );
		}
		finally
		{
			storage.DestroyInternal();
		}
	}

	/// <summary>
	/// A terrain from before maps were in regions has them whole. Copies of it stay as they are, and saving it puts them in regions.
	/// Collision baked from the old ones is still good, as they're the same maps, until they change.
	/// </summary>
	[TestMethod]
	public void SavingAnOlderTerrainPutsItsMapsInRegions()
	{
		const int resolution = 300;
		var heights = Enumerable.Range( 0, resolution * resolution ).Select( i => (ushort)(i * 31) ).ToArray();
		var controls = Enumerable.Range( 0, resolution * resolution ).Select( i => (uint)(i * 977) ).ToArray();

		static string Deflate<T>( T[] data ) where T : unmanaged
		{
			using var output = new MemoryStream();
			using ( var deflate = new DeflateStream( output, CompressionMode.Compress ) )
				deflate.Write( MemoryMarshal.AsBytes( data.AsSpan() ) );
			return Convert.ToBase64String( output.ToArray() );
		}

		var source = new TerrainStorage();
		source.LoadFromJson( new System.Text.Json.Nodes.JsonObject
		{
			["__version"] = 2,
			["Maps"] = new System.Text.Json.Nodes.JsonObject { ["heightmap"] = Deflate( heights ), ["splatmap"] = Deflate( controls ) },
			["Resolution"] = resolution,
		}.ToJsonString() );

		var old = Reload( source, forFile: false );
		Assert.IsNull( old.Tiles );
		Assert.IsNull( Reload( old, forFile: false ).Tiles, "a copy has the maps as they were" );
		Assert.AreEqual( source.MapsContentId, old.MapsContentId );

		var baked = old.MapsContentId;
		int revision = old.MapsRevision;
		var saved = Reload( old );
		Assert.IsNotNull( saved.Tiles );
		Assert.AreNotEqual( baked, saved.MapsContentId );
		Assert.AreEqual( saved.MapsContentId, old.MapsContentId );
		Assert.AreEqual( revision, old.MapsRevision, "saving isn't a change" );
		foreach ( var storage in new[] { old, saved, Reload( saved ) } )
		{
			Assert.IsTrue( storage.IsMapsId( baked ) );
			Assert.IsTrue( storage.IsMapsId( saved.MapsContentId ) );
			Assert.IsFalse( storage.IsMapsId( Guid.Empty ) );
		}

		CollectionAssert.AreEqual( heights, saved.HeightMap );
		CollectionAssert.AreEqual( controls, saved.ControlMap );
		Assert.IsNull( saved.Tiles, "the whole maps are in memory from now on, and may be edited" );

		saved.HeightMap[7]++;
		saved.MapsChanged();
		Assert.IsFalse( saved.IsMapsId( baked ) );
		var edited = Reload( saved );
		Assert.IsFalse( edited.IsMapsId( baked ) );
		Assert.AreEqual( (ushort)(heights[7] + 1), edited.HeightMap[7] );
	}

	/// <summary>
	/// A save changes a terrain's source and its maps or neither: the source names its maps by an id, which only what was saved with it has.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void FailedSaveLeavesTheLastOne( bool mapsLocked )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		var folder = Directory.CreateTempSubdirectory( "terrain" ).FullName;
		try
		{
			var path = Path.Combine( folder, "test.terrain" );
			var storage = CreateSmallStorage();
			storage.HeightMap[0] = 123;
			Assert.IsTrue( storage.SaveToDisk( path, storage.SerializeForFile().ToJsonString() ) );
			var json = File.ReadAllText( path );
			var data = SourceData.Files( path ).Single();
			var maps = File.ReadAllBytes( data );

			storage.HeightMap[0] = 456;
			var changed = storage.SerializeForFile().ToJsonString();
			Assert.AreNotEqual( json, changed );
			using ( new FileStream( mapsLocked ? data : path, FileMode.Open, FileAccess.Read, FileShare.Read ) )
				Assert.ThrowsException<IOException>( () => storage.SaveToDisk( path, changed ) );

			Assert.AreEqual( json, File.ReadAllText( path ) );
			CollectionAssert.AreEqual( maps, File.ReadAllBytes( data ) );
			Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );

			// The editor tries again
			Assert.IsTrue( storage.SaveToDisk( path, changed ) );
			Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
			var loaded = new TerrainStorage { BinaryData = File.ReadAllBytes( data ) };
			loaded.LoadFromJson( File.ReadAllText( path ) );
			Assert.AreEqual( (ushort)456, loaded.HeightMap[0] );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Playing a scene with unsaved changes takes an older terrain's maps as they're stored. Putting them in regions is for saving, and would
	/// unpack the editor's.
	/// </summary>
	[TestMethod]
	public void PlayingLeavesOlderMapsAsTheyAre()
	{
		static string Deflate<T>( T[] data ) where T : unmanaged
		{
			using var output = new MemoryStream();
			using ( var deflate = new DeflateStream( output, CompressionMode.Compress ) )
				deflate.Write( MemoryMarshal.AsBytes( data.AsSpan() ) );
			return Convert.ToBase64String( output.ToArray() );
		}

		var storage = new TerrainStorage();
		storage.LoadFromJson( new System.Text.Json.Nodes.JsonObject
		{
			["__version"] = 2,
			["Maps"] = new System.Text.Json.Nodes.JsonObject { ["heightmap"] = Deflate( new ushort[64 * 64] ), ["splatmap"] = Deflate( new uint[64 * 64] ) },
			["Resolution"] = 64,
		}.ToJsonString() );
		storage.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };

		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<Terrain>( false ).Storage = storage;

			static TerrainStorage Load( SceneFile file )
			{
				using var blobs = BlobDataSerializer.LoadFromMemory( file.BinaryData );
				var loaded = new GameObject();
				loaded.Deserialize( file.GameObjects.Single() );
				var made = loaded.Components.Get<Terrain>( true ).Storage;
				loaded.DestroyImmediate();
				return made;
			}

			var played = Load( scene.CreateSceneFile( forPlay: true ) );
			Assert.IsNull( played.Tiles );
			Assert.AreEqual( 64 * 64, played.HeightMap.Length );

			Assert.IsNotNull( Load( scene.CreateSceneFile() ).Tiles );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>A terrain whose file changes on disk is drawn and collided with as it is now.</summary>
	[TestMethod]
	public void ReloadedMapsReachTheTerrain()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var storage = CreateSmallStorage();
			var other = CreateSmallStorage();
			Array.Fill( other.HeightMap, ushort.MaxValue );

			var terrain = scene.CreateObject().Components.Create<Terrain>();
			terrain.Storage = storage;
			SceneTraceResult Drop() => scene.Trace.Ray( new Vector3( 3000, 3000, 2000 ), new Vector3( 3000, 3000, -100 ) ).Run();
			Assert.AreEqual( 0, Drop().HitPosition.z, 1f );

			storage.BinaryData = null;
			var json = other.SerializeForFile().ToJsonString();
			storage.BinaryData = other.BinaryData;
			storage.LoadFromJson( json );
			Assert.IsTrue( storage.PostReloadInternal() );
			scene.GameTick();
			Assert.AreEqual( 1000, Drop().HitPosition.z, 1f );

			// The same maps again, as after a save, leave it alone
			var shape = terrain.Shapes.Single();
			storage.BinaryData = other.BinaryData;
			storage.LoadFromJson( json );
			Assert.IsTrue( storage.PostReloadInternal() );
			Assert.AreSame( shape, terrain.Shapes.Single() );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Rays on the edges between stored tiles, and a rounding error to either side, hit the ground. The whole map's cells have such edges
	/// too, and a few rays slip between those, so it's a slope they're checked against.
	/// </summary>
	[TestMethod]
	public void RaysBetweenStoredTilesHit()
	{
		const int resolution = 2048;
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var whole = new TerrainStorage();
		whole.SetResolution( resolution );
		whole.TerrainHeight = 6553.5f;
		for ( int i = 0; i < whole.HeightMap.Length; i++ ) whole.HeightMap[i] = (ushort)(20000 + i % resolution * 7 + i / resolution * 3);
		var stored = Reload( whole );

		var terrain = scene.CreateObject().Components.Create<Terrain>();
		terrain.Storage = stored;

		int rays = 0;
		var missed = new List<string>();
		foreach ( var spacing in new[] { 0.1f, 0.4f, 1.6f, 2.1f, 4.2f, 39.37f, 40 } )
		{
			stored.TerrainSize = resolution * spacing;
			for ( int tile = 1; tile < resolution / 128; tile++ )
			{
				float edge = tile * 128 * spacing;
				for ( int off = -4; off <= 4; off++ )
				{
					float at = edge;
					for ( int i = 0; i < Math.Abs( off ); i++ ) at = off < 0 ? MathF.BitDecrement( at ) : MathF.BitIncrement( at );
					float inside = 300.4f * spacing, far = 700.6f * spacing;
					(Vector3 From, Vector3 To)[] all =
					[
						(new( at, inside, 9000 ), new( at, inside, -100 )),
						(new( inside, at, 9000 ), new( inside, at, -100 )),
						(new( at, at, 9000 ), new( at, at, -100 )),
						(new( at, inside, 9000 ), new( at, far, -100 )),
						(new( far, at, 9000 ), new( inside, at, -100 )),
						(new( at - inside, at - inside, 6000 ), new( at + inside, at + inside, -1000 )),
						(new( at + inside, at - inside, 6000 ), new( at - inside, at + inside, -1000 )),
					];

					foreach ( var (start, end) in all )
					{
						var half = new Vector3( 0.5f, 0.5f ) * spacing;
						var ray = new Ray( start + half, (end - start).Normal );
						float length = start.Distance( end );
						bool hit = terrain.RayIntersects( ray, length, out var position );
						float ground = 2000 + (position.x - half.x) / spacing * 0.7f + (position.y - half.y) / spacing * 0.3f;
						rays++;
						if ( !hit || MathF.Abs( position.z - ground ) > 0.1f )
							missed.Add( $"{spacing} tile {tile} {off}: {start} to {end} {hit} {position}, ground at {ground}" );
					}
				}
			}
		}

		Assert.IsNotNull( stored.Tiles );
		Assert.AreEqual( 0, missed.Count, $"of {rays}, {string.Join( "\n", missed.Take( 6 ) )}" );
		scene.Destroy();
	}

	/// <summary>
	/// A game's terrain is collided with, traced against, asked for its materials and drawn without its whole maps ever being in memory,
	/// and answers as one that has them does.
	/// </summary>
	[TestMethod]
	[DataRow( 512, 1f, false )]
	[DataRow( 300, 1f, false )]
	[DataRow( 385, 0.5f, false )] // a tile of one texel
	[DataRow( 512, 1f, true )]
	public void StoredMapsAnswerAsWholeOnesDo( int resolution, float scale, bool gaps )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var whole = new TerrainStorage();
		whole.SetResolution( resolution );
		whole.TerrainSize = resolution * 40;
		whole.TerrainHeight = 4000;
		whole.Materials.Add( new TerrainMaterial() );
		if ( gaps )
		{
			whole.AddRegion( new( -1, 0 ) );
			whole.AddRegion( new( 1, 1 ) );
			resolution = whole.Resolution;
		}

		var random = new Random( 11 );
		for ( int y = 0; y < resolution; y++ )
		{
			for ( int x = 0; x < resolution; x++ )
			{
				int i = y * resolution + x;
				whole.HeightMap[i] = (ushort)(20000 + 15000 * MathF.Sin( x * 0.05f ) * MathF.Cos( y * 0.04f ) + random.Next( 900 ));
				whole.ControlMap[i] = new CompactTerrainMaterial( (byte)(x / 16 % 4), (byte)(y / 16 % 4), (byte)(x + y), x % 64 < 8 && y % 64 < 12 ).Packed;
			}
		}

		var stored = Reload( whole );
		Terrain Make( TerrainStorage storage )
		{
			var go = scene.CreateObject();
			go.WorldPosition = new Vector3( 500, -300, 100 );
			go.WorldRotation = Rotation.From( 10, 25, 5 );
			go.WorldScale = scale;
			var terrain = go.Components.Create<Terrain>();
			terrain.Storage = storage;
			return terrain;
		}

		Terrain a = Make( whole ), b = Make( stored );
		float size = whole.TerrainSize;
		var corner = new Vector3( whole.Origin.x, whole.Origin.y ) * TerrainRegion.Size * 40;

		// From the middle of a region's first texels to the middle of the next's, or of where they'd be
		bool OnGround( Vector3 local ) => whole.HasRegion( a.RegionAt( a.WorldTransform.PointToWorld( local - new Vector3( 20, 20 ) ) ) );
		int hits = 0;
		for ( int i = 0; i < 3000; i++ )
		{
			// Down, along, up from below, and past the edges
			Vector3 Point( float low, float high ) => corner + new Vector3( random.Float( -0.1f, 1.1f ) * size, random.Float( -0.1f, 1.1f ) * size, random.Float( low, high ) );
			var from = Point( i % 4 == 3 ? -500 : 1000, 4500 );
			var to = i % 4 == 0 ? from.WithZ( -100 ) : Point( -500, 2500 );
			if ( i % 50 == 0 ) to = from.WithX( to.x );
			from = a.WorldTransform.PointToWorld( from );
			to = a.WorldTransform.PointToWorld( to );

			var ray = new Ray( from, (to - from).Normal );
			bool hit = a.RayIntersects( ray, from.Distance( to ), out var position, out var normal, out var fraction );
			Assert.AreEqual( hit, b.RayIntersects( ray, from.Distance( to ), out var storedPosition, out var storedNormal, out var storedFraction ), $"ray {i} {from} {to}" );
			if ( !hit ) continue;

			hits++;
			Assert.IsTrue( OnGround( position ), $"ray {i} hit a gap at {position}" );
			Assert.IsTrue( position.Distance( storedPosition ) < 0.1f, $"ray {i} hit {position} and {storedPosition}" );
			Assert.AreEqual( fraction, storedFraction, 1e-4f );
			Assert.IsTrue( normal.Distance( storedNormal ) < 1e-3f );

			var world = a.WorldTransform.PointToWorld( position );
			Assert.AreEqual( a.GetMaterialAtWorldPosition( world )?.BlendFactor, b.GetMaterialAtWorldPosition( world )?.BlendFactor );
			Assert.AreEqual( a.CollisionMaterial( position ), b.CollisionMaterial( position ) );

			bool passes = a.TraceHeightField( from, to, out var end, out _, out _ );
			Assert.AreEqual( passes, b.TraceHeightField( from, to, out var storedEnd, out _, out _ ) );
			Assert.IsTrue( end.Distance( storedEnd ) < 0.1f );
		}

		Assert.IsTrue( hits > 500, $"{hits}" );

		// Collision, one at a time
		b.Enabled = false;
		var points = Enumerable.Range( 0, 300 ).Select( _ => corner + new Vector3( random.Float( 0.02f, 0.98f ) * size, random.Float( 0.02f, 0.98f ) * size, 0 ) ).ToArray();
		SceneTraceResult[] Drop() => points.Select( p => scene.Trace.Ray( a.WorldTransform.PointToWorld( p.WithZ( 5000 ) ), a.WorldTransform.PointToWorld( p.WithZ( -100 ) ) ).Run() ).ToArray();
		var expected = Drop();
		a.Enabled = false;
		b.Enabled = true;
		foreach ( var (one, other) in expected.Zip( Drop() ) )
		{
			Assert.AreEqual( one.Hit, other.Hit );
			if ( one.Hit ) Assert.IsTrue( OnGround( a.WorldTransform.PointToLocal( one.HitPosition ) ) );
			Assert.IsTrue( one.HitPosition.Distance( other.HitPosition ) < 0.01f );
		}

		Assert.IsTrue( expected.Any( x => !x.Hit ) && expected.Any( x => x.Hit ), "holes and ground" );
		scene.GameTick();
		Assert.IsNotNull( stored.Tiles, "something unpacked the whole maps" );

		scene.Destroy();
	}

	/// <summary>
	/// Version 2 terrains stored their maps as base64 deflate data in the json. Upgrading keeps that
	/// data compressed instead of inflating it on every load; the maps must still read and save exactly.
	/// </summary>
	[TestMethod]
	public void LegacyBase64TerrainLoadsAndResavesExactly()
	{
		const int resolution = 16;
		var heights = Enumerable.Range( 0, resolution * resolution ).Select( i => (ushort)(i * 31) ).ToArray();
		var controls = Enumerable.Range( 0, resolution * resolution ).Select( i => (uint)(i * 977) ).ToArray();

		static string Deflate<T>( T[] data ) where T : unmanaged
		{
			using var output = new System.IO.MemoryStream();
			using ( var deflate = new System.IO.Compression.DeflateStream( output, System.IO.Compression.CompressionMode.Compress ) )
				deflate.Write( System.Runtime.InteropServices.MemoryMarshal.AsBytes( data.AsSpan() ) );
			return System.Convert.ToBase64String( output.ToArray() );
		}

		var legacyJson = new System.Text.Json.Nodes.JsonObject
		{
			["__version"] = 2,
			["Maps"] = new System.Text.Json.Nodes.JsonObject { ["heightmap"] = Deflate( heights ), ["splatmap"] = Deflate( controls ) },
			["Resolution"] = resolution,
			["TerrainSize"] = 1000.0f,
			["TerrainHeight"] = 100.0f,
		}.ToJsonString();

		var legacy = new TerrainStorage();
		legacy.LoadFromJson( legacyJson );

		Assert.AreEqual( resolution, legacy.Resolution );

		// Save before anything reads the maps, so the still-compressed legacy data is what gets written
		var json = legacy.Serialize().ToJsonString();
		var reloaded = new TerrainStorage();
		reloaded.BinaryData = legacy.BinaryData;
		reloaded.LoadFromJson( json );

		CollectionAssert.AreEqual( heights, legacy.HeightMap );
		CollectionAssert.AreEqual( controls, legacy.ControlMap );

		CollectionAssert.AreEqual( heights, reloaded.HeightMap, "Saving an upgraded terrain keeps its heights" );
		CollectionAssert.AreEqual( controls, reloaded.ControlMap, "Saving an upgraded terrain keeps its control map" );
	}

	/// <summary>
	/// Terrain component defaults and property clamps, exercised on a disabled component so
	/// no scene object or GPU resources are touched: it is always a concave static collider,
	/// shadows default to Off (unlike ModelRenderer), the clipmap properties clamp to their
	/// documented ranges except SubdivisionLodCount which is unclamped, and the size
	/// properties read zero / ignore writes until a storage is assigned, after which they
	/// write through to the storage.
	/// </summary>
	[TestMethod]
	public void ComponentDefaultsAndClampsWhileDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );

		Assert.IsTrue( terrain.IsConcave, "Terrain is always concave" );
		Assert.IsTrue( terrain.Static, "Concave colliders are forced static" );
		terrain.Static = false;
		Assert.IsTrue( terrain.Static, "The static flag cannot be turned off on a concave collider" );

		Assert.IsNull( terrain.Storage );
		Assert.IsTrue( terrain.EnableCollision );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.Off, terrain.RenderType, "Terrain defaults to not casting shadows" );
		Assert.AreEqual( 1.0f, terrain.LodPixelError );
		Assert.AreEqual( 16_000_000, terrain.TriangleBudget );
		Assert.AreEqual( 1, terrain.SubdivisionFactor );

		Assert.AreEqual( 0.0f, terrain.TerrainSize, "Size reads zero with no storage" );
		Assert.AreEqual( 0.0f, terrain.TerrainHeight );
		terrain.TerrainSize = 5000.0f;
		Assert.AreEqual( 0.0f, terrain.TerrainSize, "Size writes are ignored with no storage" );

		terrain.LodPixelError = 0.0f;
		Assert.AreEqual( 0.25f, terrain.LodPixelError, "LOD pixel error clamps to a minimum of 0.25" );
		terrain.LodPixelError = 100.0f;
		Assert.AreEqual( 8.0f, terrain.LodPixelError, "LOD pixel error clamps to a maximum of 8" );
		terrain.TriangleBudget = 0;
		Assert.AreEqual( 100_000, terrain.TriangleBudget, "A budget too small to draw anything clamps" );

		terrain.SubdivisionFactor = 0;
		Assert.AreEqual( 1, terrain.SubdivisionFactor, "Subdivision factor clamps to 1..4" );
		terrain.SubdivisionFactor = 9;
		Assert.AreEqual( 4, terrain.SubdivisionFactor );

		var storage = CreateSmallStorage();
		terrain.Storage = storage;

		Assert.AreEqual( 6400.0f, terrain.TerrainSize, "Size reads through to the storage" );
		Assert.AreEqual( 1000.0f, terrain.TerrainHeight );
		terrain.TerrainSize = 1234.0f;
		terrain.TerrainHeight = 777.0f;
		Assert.AreEqual( 1234.0f, storage.TerrainSize, "Size writes through to the storage" );
		Assert.AreEqual( 777.0f, storage.TerrainHeight );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Clipmap settings written to an enabled terrain that has no storage yet - as a scene's terrain deserializes, its
	/// clipmap settings before its storage - are kept without making a clipmap (which threw reading the missing storage).
	/// Once it has storage, a setting rebuilds the clipmap it made.
	/// </summary>
	[TestMethod]
	public void ClipmapSettingsBeforeStorageMakeNoClipmap()
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var sceneScope = scene.Push();

		var baseline = scene.SceneWorld.SceneObjects.Count();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>();
		Assert.IsTrue( terrain.Active );
		Assert.IsNull( terrain.Storage );

		terrain.LodPixelError = 2.0f;
		terrain.SubdivisionFactor = 2;

		Assert.AreEqual( 2.0f, terrain.LodPixelError );
		Assert.AreEqual( 2, terrain.SubdivisionFactor );
		Assert.AreEqual( baseline, scene.SceneWorld.SceneObjects.Count(), "no clipmap without storage" );

		terrain.Storage = CreateSmallStorage();
		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.Count(), "the clipmap, once there's storage" );

		terrain.SubdivisionFactor = 3;
		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.Count(), "a setting rebuilds the one clipmap" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Terrain component configuration - collision switch, clipmap settings, shadow mode,
	/// material override and inherited collider surface overrides - survives a GameObject
	/// serialize/deserialize round trip, including the disabled state. The storage was
	/// created in code so it has no resource path: it serializes as a null reference and
	/// the deserialized component comes back with no storage.
	/// </summary>
	[TestMethod]
	public void ComponentSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var mat = Material.Load( "materials/default/white.vmat" );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = CreateSmallStorage();
		terrain.EnableCollision = false;
		terrain.LodPixelError = 2.0f;
		terrain.TriangleBudget = 4_000_000;
		terrain.SubdivisionFactor = 2;
		terrain.RenderType = ModelRenderer.ShadowRenderType.ShadowsOnly;
		terrain.MaterialOverride = mat;
		terrain.Friction = 0.25f;

		var clone = RenderTestUtility.SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<Terrain>( true );

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a Terrain" );
		Assert.IsFalse( loaded.Enabled, "The disabled state should round trip" );
		Assert.IsNull( loaded.Storage, "A pathless programmatic storage serializes as null and does not survive" );
		Assert.IsFalse( loaded.EnableCollision );
		Assert.AreEqual( 2.0f, loaded.LodPixelError );
		Assert.AreEqual( 4_000_000, loaded.TriangleBudget );
		Assert.AreEqual( 2, loaded.SubdivisionFactor );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.ShadowsOnly, loaded.RenderType );
		Assert.AreEqual( mat.Name, loaded.MaterialOverride?.Name, "Material override should round trip by path" );
		Assert.AreEqual( 0.25f, loaded.Friction );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Cloning in the editor deep-copies embedded storage, and the copy gets its own maps.
	/// </summary>
	[TestMethod]
	public void EditorCloneCopiesEmbeddedStorageMaps()
	{
		var isEditor = typeof( Application ).GetProperty( nameof( Application.IsEditor ) );
		var wasEditor = Application.IsEditor;
		var scene = new Scene();
		try
		{
			isEditor.SetValue( null, true );
			using var sceneScope = scene.Push();

			var storage = CreateSmallStorage();
			Array.Fill( storage.HeightMap, (ushort)1234 );
			storage.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };

			var go = scene.CreateObject();
			go.Components.Create<Terrain>().Storage = storage;

			var copy = go.Clone().Components.Get<Terrain>().Storage;
			storage.HeightMap[0] = 1;

			Assert.AreNotSame( storage, copy );
			Assert.AreEqual( 1234, copy.HeightMap[0] );
		}
		finally
		{
			isEditor.SetValue( null, wasEditor );
			scene.Destroy();
		}
	}

	/// <summary>
	/// Enabling a Terrain with a storage builds a heightfield physics shape on a static
	/// keyframe body. The collider's local bounds come from the heightfield content: the
	/// ground plane spans (resolution-1) x cell size on the two ground axes and the raised
	/// plateau reaches the full terrain height on the up axis. In the test host the render
	/// system is the empty device, so the clipmap scene object is never created - GpuBuffer
	/// handles are invalid and the buffer upload inside OnEnabled throws, which the enable
	/// callback batch swallows after the collider was already built - but the CPU-side
	/// height and control map textures do get created. Disabling tears down the shapes,
	/// the keyframe body and the texture maps.
	/// </summary>
	[TestMethod]
	public void EnableWithStorageBuildsHeightfieldCollider()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var sceneObjectBaseline = scene.SceneWorld.SceneObjects.Count();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		Assert.AreEqual( 0, terrain.Shapes.Count, "No shapes while disabled" );

		terrain.Enabled = true;

		Assert.IsTrue( terrain.Active );
		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling should build one heightfield shape" );

		var shape = terrain.Shapes[0];
		Assert.IsTrue( shape.IsValid() );
		Assert.AreSame( terrain, shape.Collider, "The shape should link back to the terrain collider" );
		Assert.IsFalse( shape.IsTrigger );

		Assert.IsTrue( terrain.KeyBody.IsValid(), "Terrain collides through a keyframe body" );
		Assert.AreEqual( PhysicsBodyType.Static, terrain.KeyBody.BodyType, "A concave collider is a static body" );

		// Body-space heightfield bounds: 63 cells x 100 units on the ground axes, plateau
		// height of exactly TerrainHeight on the up axis (raw 65535 * 1000 / 65535).
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.x, 1.0f );
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.y, 1.0f );
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.z, 1.0f );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.x, 1.0f, "Ground axis spans (resolution-1) * cell size" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Maxs.y, 1.0f, "The plateau reaches the full terrain height" );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.z, 1.0f );

		Assert.AreEqual( sceneObjectBaseline + (Graphics.IsAvailable ? 1 : 0), scene.SceneWorld.SceneObjects.Count() );

		if ( Graphics.IsAvailable )
		{
			Assert.IsNotNull( terrain.HeightMap );
			Assert.AreEqual( 64, terrain.HeightMap.Width );
			Assert.AreEqual( 64, terrain.HeightMap.Height );
			Assert.IsNotNull( terrain.ControlMap );
		}
		else
		{
			Assert.IsNull( terrain.HeightMap );
			Assert.IsNull( terrain.ControlMap );
		}

		scene.GameTick();

		Assert.IsTrue( shape.IsValid(), "The shape survives ticking" );

		terrain.Enabled = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Disabling should destroy the shapes" );
		Assert.IsNull( terrain.KeyBody, "Disabling should destroy the keyframe body" );
		Assert.IsNull( terrain.HeightMap, "Disabling should dispose the heightmap texture" );
		Assert.IsNull( terrain.ControlMap );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The heightfield collider follows the terrain's lifetime, and is solid to physics traces
	/// rather than just present: enabling builds exactly one shape that a trace dropped onto the
	/// plateau hits, disabling removes it, enabling again builds it again, and destroying the
	/// terrain - the component or its GameObject - removes it for good. Enabling builds the shape
	/// once, from the collider's own enable, so this pins that nothing relied on the second build
	/// Terrain.OnEnabled used to do.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ColliderFollowsEnableDisableAndDestroy( bool destroyGameObject )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		// Straight down onto the middle of the plateau, which is at the full terrain height
		SceneTraceResult Drop() => scene.Trace.Ray( new Vector3( 3200, 3200, 2000 ), new Vector3( 3200, 3200, -500 ) ).Run();

		Assert.IsFalse( Drop().Hit, "A disabled terrain has nothing to hit" );

		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling builds one heightfield shape" );
		var hit = Drop();
		Assert.IsTrue( hit.Hit, "An enabled terrain is solid" );
		Assert.AreEqual( 1000.0f, hit.HitPosition.z, 5.0f, "The trace lands on the plateau" );
		Assert.AreSame( go, hit.GameObject );

		var firstShape = terrain.Shapes[0];
		terrain.Enabled = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Disabling removes the shape" );
		Assert.IsFalse( firstShape.IsValid(), "The removed shape is gone from physics" );
		Assert.IsFalse( Drop().Hit, "A disabled terrain isn't solid" );

		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling again builds the shape again" );
		Assert.IsTrue( Drop().Hit, "A re-enabled terrain is solid again" );
		Assert.AreEqual( 1000.0f, Drop().HitPosition.z, 5.0f );

		var lastShape = terrain.Shapes[0];
		if ( destroyGameObject )
			go.Destroy();
		else
			terrain.Destroy();

		scene.ProcessDeletes();

		Assert.IsFalse( lastShape.IsValid(), "Destroying the terrain removes its shape from physics" );
		Assert.IsFalse( Drop().Hit, "A destroyed terrain isn't solid" );
	}

	/// <summary>
	/// The heightfield <see cref="AsksForHeightfield"/> asks for, as it's loaded from a compiled scene.
	/// </summary>
	static PhysicsGroupDescription CookHeightfield( PhysicsBody body )
	{
		var shape = body.AddHeightFieldShape( new ushort[4], null, 2, 2, 1, 1 );
		var baked = Sandbox.Resources.VPhysWriter.WriteHeightField( shape._shape );
		shape.Remove();

		var directory = System.IO.Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", "terrain_tests" );
		var name = $"{Guid.NewGuid():N}.vphys";
		System.IO.Directory.CreateDirectory( directory );
		try
		{
			System.IO.File.WriteAllBytes( System.IO.Path.Combine( directory, name + "_c" ), baked );
			var cooked = PhysicsGroupDescription.Load( $"terrain_tests/{name}" );
			Assert.IsNotNull( cooked );
			return cooked;
		}
		finally
		{
			System.IO.Directory.Delete( directory, true );
		}
	}

	/// <summary>
	/// True if adding a heightfield gets as far as asking Box3D for the shape. A destroyed collider has no
	/// GameObject to read tags from, so describing the shape throws just before Box3D is asked. A moving
	/// body that isn't turned away is caught there, rather than by the access violation that follows.
	/// </summary>
	static bool AsksForHeightfield( PhysicsBody body, Collider destroyed, PhysicsGroupDescription cooked = null )
	{
		using var creation = body._body.BeginShapeCreation( destroyed );

		try
		{
			var shape = cooked is null
				? body.AddHeightFieldShape( new ushort[4], null, 2, 2, 1, 1 )
				: body._body.AddHeightFieldShape( cooked, 2, 1, 1, default );

			Assert.IsNull( shape );
			return false;
		}
		catch ( NullReferenceException )
		{
			return true;
		}
	}

	/// <summary>
	/// Box3D only creates heightfields on static bodies and returns a null shape id for any other,
	/// which the native shape was built from. A moving body gets no heightfield, from samples or
	/// cooked, while a static one still does, and a terrain on a Rigidbody builds no collider on it.
	/// </summary>
	[TestMethod]
	public void HeightfieldNeedsStaticBody()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var destroyed = scene.CreateObject().Components.Create<BoxCollider>( false );
		destroyed.Destroy();
		Assert.IsNull( destroyed.GameObject );

		var ground = new PhysicsBody( scene.PhysicsWorld ) { BodyType = PhysicsBodyType.Static };
		var cooked = CookHeightfield( ground );
		Assert.IsTrue( AsksForHeightfield( ground, destroyed ), "A static body can hold a heightfield" );
		Assert.IsTrue( AsksForHeightfield( ground, destroyed, cooked ), "A static body can hold a cooked heightfield" );

		foreach ( var type in new[] { PhysicsBodyType.Dynamic, PhysicsBodyType.Keyframed } )
		{
			var moving = new PhysicsBody( scene.PhysicsWorld ) { BodyType = type };
			Assert.IsFalse( AsksForHeightfield( moving, destroyed ), $"Box3D has no heightfield to give a {type} body" );
			Assert.IsFalse( AsksForHeightfield( moving, destroyed, cooked ), $"Box3D has no cooked heightfield to give a {type} body" );

			Assert.IsNull( moving.AddHeightFieldShape( new ushort[4], null, 2, 2, 1, 1 ) );
			Assert.AreEqual( 0, moving.ShapeCount );
		}

		var shape = ground.AddHeightFieldShape( new ushort[4], null, 2, 2, 1, 1 );
		Assert.IsTrue( shape.IsValid() );
		Assert.IsTrue( shape.IsHeightfieldShape );
		Assert.AreSame( ground, shape.Body );
		Assert.AreEqual( 1, ground.ShapeCount );

		var go = scene.CreateObject();
		var rigidbody = go.Components.Create<Rigidbody>();
		rigidbody.Gravity = false;
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = CreateSmallStorage();
		terrain.Enabled = true;

		Assert.AreSame( rigidbody, terrain.Rigidbody );
		Assert.AreNotEqual( PhysicsBodyType.Static, rigidbody.PhysicsBody.BodyType );
		Assert.AreEqual( 0, terrain.Shapes.Count, "No heightfield on the moving body" );
		Assert.AreEqual( 0, rigidbody.PhysicsBody.ShapeCount );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// CPU height edits reach the collider in place: UpdateCollision pushes the new heights
	/// into the live heightfield shape and expands its cached local AABB so raised terrain is
	/// no longer culled by the broadphase or the height field's narrowphase early-out. The
	/// expansion is one-directional, so lowering does not retighten the bounds until the shape
	/// is rebuilt from storage by toggling EnableCollision.
	/// </summary>
	[TestMethod]
	public void HeightEditsReachColliderOnRebuild()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count );
		Assert.AreEqual( 0.0f, terrain.Shapes[0].LocalBounds.Maxs.y, 1.0f, "A flat terrain has no height extent" );
		Assert.AreEqual( 6300.0f, terrain.Shapes[0].LocalBounds.Maxs.x, 1.0f );

		// Raise the entire terrain to maximum height and push it into the live shape.
		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = ushort.MaxValue;
		}

		terrain.UpdateCollision( Terrain.SyncFlags.Height, new RectInt( 0, 0, 64, 64 ) );

		Assert.AreEqual( 1, terrain.Shapes.Count, "In-place updates keep the same shape" );
		Assert.AreEqual( 1000.0f, terrain.Shapes[0].LocalBounds.Maxs.y, 1.0f, "In-place height edits expand the shape's cached bounds to the raised heights" );

		terrain.EnableCollision = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Turning collision off destroys the shapes" );

		terrain.EnableCollision = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Turning collision back on rebuilds from storage" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Maxs.y, 1.0f, "The rebuilt shape sees the raised heights" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Mins.y, 1.0f, "A uniformly raised terrain has its floor at full height too" );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.x, 1.0f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Collision edited in place is what's built from the same maps, wherever the edit is, whether they're read from regions or whole. With
	/// gaps, everything that can be hit is.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( false, true )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public void EditedCollisionIsWhatWouldBeBuilt( bool gaps, bool whole )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = new TerrainStorage { TerrainSize = TerrainRegion.Size * 100, TerrainHeight = 5000 };
		storage.AddRegion( new( 1, 1 ) );
		if ( !gaps )
		{
			storage.AddRegion( new( 1, 0 ) );
			storage.AddRegion( new( 0, 1 ) );
		}

		int size = storage.Resolution;
		var random = new Random( 7 );
		var heights = new ushort[size * size];
		for ( int i = 0; i < heights.Length; i++ ) heights[i] = (ushort)(20000 + 6000 * MathF.Sin( i % size * 0.02f ) * MathF.Cos( i / size * 0.03f ) + random.Next( 300 ));

		// In-place edits only ever grow the bounds, so these are as far as they go
		(heights[0], heights[1]) = (0, ushort.MaxValue);
		Editor.TerrainEditor.TerrainMaps.Set( storage, heights );
		if ( whole ) _ = storage.HeightMap;

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		foreach ( var part in new[] { new RectInt( 101, 203, 77, 58 ), new RectInt( 490, 470, 60, 90 ), new RectInt( 500, 20, 12, 40 ), new RectInt( 1000, 990, 24, 34 ), new RectInt( 700, 511, 3, 1 ) } )
		{
			var texels = storage.Source.Heights.Read( part );
			var control = storage.Source.Control.Read( part );
			for ( int i = 0; i < texels.Length; i++ )
			{
				texels[i] = (ushort)(15000 + random.Next( 9000 ));
				control[i] = new CompactTerrainMaterial( control[i] ) { IsHole = random.Next( 9 ) == 0 }.Packed;
			}

			if ( storage.Write( part, texels ) is not { } changed )
			{
				Assert.IsTrue( gaps );
				continue;
			}

			if ( storage.Write( part, control ) is { } painted ) changed.Add( painted );
			terrain.ApplyStorageChanges( Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, changed );
			Assert.AreEqual( whole, storage.Tiles is null );

			var shape = terrain.Shapes[0];
			var (bytes, hits) = (Bytes(), Hits());
			terrain.EnableCollision = false;
			terrain.EnableCollision = true;
			Assert.AreNotSame( shape, terrain.Shapes[0] );
			CollectionAssert.AreEqual( Hits(), hits, $"{part}" );
			Assert.IsTrue( hits.Distinct().Count() > 5 );

			// What's under a gap has no effect
			if ( !gaps ) Assert.IsTrue( Bytes().AsSpan().SequenceEqual( bytes ), $"{part}" );

			byte[] Bytes() => VPhysWriter.WriteHeightField( terrain.Shapes[0]._shape );

			float[] Hits()
			{
				var hits = new List<float>();
				for ( float y = part.Top - 2.75f; y < part.Bottom + 3; y += 1.5f )
					for ( float x = part.Left - 2.75f; x < part.Right + 3; x += 1.5f )
						hits.Add( scene.Trace.Ray( new Vector3( x * 100, y * 100, 6000 ), new Vector3( x * 100, y * 100, -100 ) ).Run() is { Hit: true } hit ? hit.HitPosition.z : -1 );

				return hits.ToArray();
			}
		}

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Applying CPU storage changes updates terrain dependencies and emits one notification.
	/// Collision-only refreshes remain side-effect free for modification listeners.
	/// </summary>
	[TestMethod]
	public void StorageChangesSynchronizeAndNotify()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		var notificationCount = 0;
		var notifiedFlags = default( Terrain.SyncFlags );
		var notifiedRegion = default( RectInt );
		var colliderHeightAtNotification = 0.0f;
		terrain.OnTerrainModified += ( flags, region ) =>
		{
			notificationCount++;
			notifiedFlags = flags;
			notifiedRegion = region;
			colliderHeightAtNotification = terrain.Shapes[0].LocalBounds.Maxs.y;
		};

		var dirtyRegion = new RectInt( -16, -16, 96, 96 );
		terrain.UpdateCollision( Terrain.SyncFlags.Height, dirtyRegion );
		Assert.AreEqual( 0, notificationCount, "Updating collision alone is not a terrain modification" );

		storage.HeightMap[^1] = ushort.MaxValue;
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, dirtyRegion );

		Assert.AreEqual( 1, notificationCount );
		Assert.AreEqual( Terrain.SyncFlags.Height, notifiedFlags );
		Assert.AreEqual( 0, notifiedRegion.Left );
		Assert.AreEqual( 64, notifiedRegion.Right );
		Assert.AreEqual( 0, notifiedRegion.Top );
		Assert.AreEqual( 64, notifiedRegion.Bottom );
		Assert.AreEqual( 1000.0f, colliderHeightAtNotification, 1.0f, "Storage changes reach the live collider before notification" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	static Terrain CreateDrawnTerrain( Scene scene )
	{
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = CreateSmallStorage();
		terrain.Enabled = true;

		// Creating the texture maps does this, on a machine with a GPU
		terrain.BuildHeightData();
		return terrain;
	}

	static ushort HighestBound( Terrain terrain )
	{
		Assert.IsTrue( terrain._heightBounds.Query( 0, 0, 64, 64, out _, out var high ) );
		return high;
	}

	/// <summary>
	/// Editing heights refreshes what culling and detail go by, however the edit gets to the GPU. Left stale, raised ground is
	/// culled while it's on screen, and new relief is drawn as the flat ground it was.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HeightEditsRefreshBoundsAndErrors( bool syncWholeTexture )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var terrain = CreateDrawnTerrain( scene );
		var region = new RectInt( 40, 40, 8, 8 );

		Assert.IsTrue( HighestBound( terrain ) < ushort.MaxValue );
		var before = terrain._lodTree.Error( 1, 1, 1 );

		terrain.Storage.HeightMap[44 * 64 + 45] = ushort.MaxValue;
		if ( syncWholeTexture ) terrain.SyncGPUTexture();
		else terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, region );

		Assert.AreEqual( ushort.MaxValue, HighestBound( terrain ), "Culling knows the new height at once" );
		Assert.AreEqual( syncWholeTexture ? new RectInt( 0, 0, 64, 64 ) : region, terrain._staleErrors, "Its errors aren't known yet" );

		terrain._lodTreeBuild.Wait();
		terrain.ApplyLodTree();
		Assert.IsNull( terrain._staleErrors );
		Assert.IsTrue( terrain._lodTree.Error( 1, 1, 1 ) > before, "The spike is an error to draw coarse" );

		var bounds = terrain._heightBounds;
		terrain.Storage.ControlMap[10 * 64 + 10] = new CompactTerrainMaterial( 0 ) { IsHole = true }.Packed;
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Control, new RectInt( 10, 10, 1, 1 ) );
		Assert.AreSame( bounds, terrain._heightBounds, "Painting doesn't change heights" );
		Assert.IsTrue( terrain._holes.Any );
		Assert.IsTrue( terrain._holes.HasEdge( 0, 0, 0 ) );

		terrain.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A region sculpted on the GPU stays at full detail until that region is read back, whatever else is read back or built
	/// meanwhile, and its errors stay unknown until a build that started after it was.
	/// </summary>
	[TestMethod]
	public void SculptedRegionsWaitForTheirOwnReadBack()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var terrain = CreateDrawnTerrain( scene );

		var a = new RectInt( 0, 0, 8, 8 );
		var b = new RectInt( 30, 30, 8, 8 );

		terrain.HeightsChangedOnGpu( a );
		terrain.HeightsChangedOnGpu( new RectInt( 4, 0, 8, 8 ) );
		Assert.AreEqual( 1, terrain._unread.Count, "A stroke's dabs are one region" );
		terrain.HeightsChangedOnGpu( b );

		terrain.ReadBackFromGpu( Terrain.SyncFlags.Height, a );
		Assert.AreEqual( 2, terrain._unread.Count, "Only part of the first stroke was read" );
		terrain.ReadBackFromGpu( Terrain.SyncFlags.Control, new RectInt( 0, 0, 64, 64 ) );
		Assert.AreEqual( 2, terrain._unread.Count, "Heights weren't read" );
		terrain.ReadBackFromGpu( Terrain.SyncFlags.Height, new RectInt( 0, 0, 12, 8 ) );
		Assert.AreEqual( (b, Terrain.SyncFlags.Height), terrain._unread.Single() );

		// The first read back's build finishes having started before the second: its result is used, but not trusted there
		var first = terrain._lodTreeBuild;
		first.Wait();
		if ( terrain._lodTreeBuild == first )
		{
			terrain.HeightsChanged( a );
			terrain._lodTreeBuild = first;
			terrain.ApplyLodTree();
		}

		// Builds finish until they've caught up. The unread stroke is still unread
		while ( terrain._lodTreeBuild is { } build )
		{
			Assert.IsNotNull( terrain._staleErrors );
			build.Wait();
			terrain.ApplyLodTree();
		}

		Assert.IsNull( terrain._staleErrors );
		Assert.AreEqual( 1, terrain._unread.Count, "No build stands in for a read back" );

		// Up to the map's last row and column, though the brush goes past them
		terrain.ReadBackFromGpu( Terrain.SyncFlags.Height, b );
		terrain.HeightsChangedOnGpu( new RectInt( 60, 60, 20, 20 ) );
		terrain.ReadBackFromGpu( Terrain.SyncFlags.Height, new RectInt( 60, 60, 4, 4 ) );
		Assert.AreEqual( 0, terrain._unread.Count );

		terrain.ControlChangedOnGpu( b );
		terrain.SyncGPUTexture();
		Assert.AreEqual( 0, terrain._unread.Count, "Uploading the CPU's maps overwrites what wasn't read" );

		terrain.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The ground drawn at full detail is the ground collided with: the block mesh's triangles over the texels' heights, as
	/// the vertex shader places them, meet a cast at every point. Vertices off the collision's lattice, or cells split along
	/// the other diagonal, leave feet floating over ridges and sunk into dips.
	/// </summary>
	[TestMethod]
	public void DrawnGroundIsTheCollisionGround()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var storage = CreateSmallStorage();
		var random = new Random( 11 );
		for ( int i = 0; i < storage.HeightMap.Length; i++ ) storage.HeightMap[i] = (ushort)random.Next( 65536 );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>();
		terrain.Storage = storage;

		const int cells = 63;
		var indices = TerrainClipmap.BlockIndices( cells );
		float scale = storage.TerrainSize / storage.Resolution;
		Vector3 Vertex( int index )
		{
			int x = index % (cells + 1), y = index / (cells + 1);
			return new Vector3( (x + 0.5f) * scale, (y + 0.5f) * scale, storage.HeightMap[y * storage.Resolution + x] / 65535.0f * storage.TerrainHeight );
		}

		for ( int i = 0; i < 500; i++ )
		{
			int triangle = random.Next( indices.Count / 3 ) * 3;
			Vector3 a = Vertex( indices[triangle] ), b = Vertex( indices[triangle + 1] ), c = Vertex( indices[triangle + 2] );
			float u = random.Float( 0.05f, 0.9f ), v = random.Float( 0.05f, 0.95f - u );
			var drawn = a + (b - a) * u + (c - a) * v;

			Assert.IsTrue( terrain.RayIntersects( new Ray( drawn.WithZ( 5000 ), Vector3.Down ), 10000, out var hit ) );
			Assert.AreEqual( drawn.z, hit.z, 0.5f, $"at {drawn.x / scale},{drawn.y / scale}" );

			var trace = scene.Trace.Ray( drawn.WithZ( 5000 ), drawn.WithZ( -5000 ) ).Run();
			Assert.IsTrue( trace.Hit );
			Assert.AreEqual( drawn.z, trace.HitPosition.z, 0.5f, "the collider agrees with the cast" );
		}

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A render mesh trace goes through painted holes to the ground behind, as a physics trace does, and names the material
	/// it lands on. The far edges of the map have a material too.
	/// </summary>
	[TestMethod]
	public void RenderTracesPassHolesAndKnowTheMaterial()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var storage = CreateSmallStorage();
		var surface = new Surface();
		storage.Materials.Add( new TerrainMaterial() );
		storage.Materials.Add( new TerrainMaterial { Surface = surface } );

		// Two ridges, the first with a hole through its near face, and the second material past x 32
		for ( int y = 0; y < 64; y++ )
		{
			for ( int x = 0; x < 64; x++ )
			{
				if ( x is (>= 20 and < 26) or (>= 40 and < 46) ) storage.HeightMap[y * 64 + x] = ushort.MaxValue;
				storage.ControlMap[y * 64 + x] = new CompactTerrainMaterial( (byte)(x >= 32 ? 1 : 0) ) { IsHole = x is >= 18 and < 21 && y is >= 30 and < 34 }.Packed;
			}
		}

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>();
		terrain.Storage = storage;

		// What a render mesh trace calls, which only the editor can make, against the physics trace
		(Vector3 Position, float Fraction) Trace( float y )
		{
			var start = new Vector3( 1000, y, 500 );
			var end = new Vector3( 6000, y, 500 );
			Assert.IsTrue( terrain.TraceHeightField( start, end, out var position, out _, out var fraction ) );

			var physics = scene.Trace.Ray( start, end ).Run();
			Assert.IsTrue( physics.Hit );
			Assert.AreEqual( physics.HitPosition.x, position.x, 1f );
			return (position, fraction);
		}

		var face = Trace( 1000 );
		Assert.AreEqual( 2000, face.Position.x, 60, "The near face stops it away from the hole" );
		Assert.AreEqual( terrain.Surface, terrain.SurfaceAt( face.Position ) );

		var through = Trace( 3200 );
		Assert.AreEqual( 4000, through.Position.x, 60, "Through the hole it reaches the ridge behind" );
		Assert.AreEqual( surface, terrain.SurfaceAt( through.Position ) );
		Assert.AreEqual( (through.Position.x - 1000) / 5000, through.Fraction, 0.001f );

		foreach ( var edge in new Vector3[] { new( 6400, 6400, 0 ), new( 6400, 0, 0 ), new( 6400, 3000, 0 ) } )
			Assert.AreEqual( 1, terrain.GetMaterialAtWorldPosition( edge )?.BaseTextureId );
		Assert.AreEqual( 0, terrain.GetMaterialAtWorldPosition( new Vector3( 0, 6400, 0 ) )?.BaseTextureId );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Uploading an edit forgets only the unread strokes inside it, in the map it uploads. Forgetting others would draw them
	/// coarse while their heights are still unknown.
	/// </summary>
	[TestMethod]
	public void UploadingARegionKeepsStrokesOutsideIt()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var terrain = CreateDrawnTerrain( scene );
		var inside = new RectInt( 4, 4, 4, 4 );
		var outside = new RectInt( 30, 30, 8, 8 );

		terrain.HeightsChangedOnGpu( inside );
		terrain.ControlChangedOnGpu( inside );
		terrain.HeightsChangedOnGpu( outside );
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, new RectInt( 0, 0, 32, 32 ) );

		CollectionAssert.AreEquivalent( new[] { (inside, Terrain.SyncFlags.Control), (outside, Terrain.SyncFlags.Height) }, terrain._unread );

		terrain.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// RayIntersects casts against the CPU heightmap without needing the component enabled.
	/// The heightfield occupies half a cell to (resolution - 0.5) cells on the local X and Y
	/// axes with height along local Z: a downward ray over the raised plateau hits at the
	/// full terrain height, a ray over the untouched base hits at zero, and the reported
	/// position stays in terrain-local space even when the GameObject is moved.
	/// </summary>
	[TestMethod]
	public void RayIntersectsReportsLocalHeightfieldHits()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		// Straight down onto the middle of the plateau.
		var hitPlateau = terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out var plateauPosition );

		Assert.IsTrue( hitPlateau, "A downward ray over the plateau should hit" );
		Assert.AreEqual( 3200.0f, plateauPosition.x, 1.0f, "A vertical ray keeps its horizontal position" );
		Assert.AreEqual( 3200.0f, plateauPosition.y, 1.0f );
		Assert.AreEqual( 1000.0f, plateauPosition.z, 1.0f, "The plateau surface sits at the full terrain height" );

		// Straight down onto the flat base region away from the plateau.
		var hitBase = terrain.RayIntersects( new Ray( new Vector3( 800, 800, 1500 ), Vector3.Down ), 4000.0f, out var basePosition );

		Assert.IsTrue( hitBase, "A downward ray over the base should hit" );
		Assert.AreEqual( 800.0f, basePosition.x, 1.0f );
		Assert.AreEqual( 800.0f, basePosition.y, 1.0f );
		Assert.AreEqual( 0.0f, basePosition.z, 1.0f, "The untouched base sits at height zero" );

		// Moving the GameObject up moves the surface in world space, but the reported
		// position stays local to the terrain.
		go.WorldPosition = new Vector3( 0, 0, 500 );

		var hitElevated = terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 2500 ), Vector3.Down ), 4000.0f, out var elevatedPosition );

		Assert.IsTrue( hitElevated, "The ray accounts for the GameObject transform" );
		Assert.AreEqual( 1000.0f, elevatedPosition.z, 1.0f, "The hit position is local to the terrain, not world space" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// RayIntersects guard rails: no storage means a quiet miss, a ray cast away from the
	/// terrain misses, a non-positive resolution throws, and a heightmap whose length does
	/// not match resolution squared is rejected as invalid terrain data.
	/// </summary>
	[TestMethod]
	public void RayIntersectsGuardsAgainstBadStorage()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );

		Assert.IsFalse( terrain.RayIntersects( new Ray( new Vector3( 100, 100, 1000 ), Vector3.Down ), 2000.0f, out _ ), "No storage should be a quiet miss" );

		var storage = CreateSmallStorage();
		terrain.Storage = storage;

		Assert.IsFalse( terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Up ), 4000.0f, out _ ), "A ray cast away from the terrain should miss" );

		storage.HeightMap = new ushort[16];

		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out _ );
		}, "A heightmap that does not match resolution squared is invalid" );

		storage.SetResolution( 0 );

		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out _ );
		}, "A non-positive resolution is rejected" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Closest-point queries agree with the Z-up heightmap before and after collider rebuilds.
	/// </summary>
	[TestMethod]
	[DataRow( 0.0f )]
	[DataRow( 300.0f )]
	public void FindClosestPointSnapsToHeightfieldSurface( float elevation )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );
		var go = scene.CreateObject();
		go.WorldPosition = Vector3.Up * elevation;
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		for ( int stage = 0; stage < 3; stage++ )
		{
			if ( stage == 1 )
			{
				terrain.EnableCollision = false;
				terrain.EnableCollision = true;
			}
			else if ( stage == 2 )
			{
				elevation += 200;
				go.WorldPosition = Vector3.Up * elevation;
				scene.GameTick();
			}

			Assert.IsTrue( terrain.KeyBody.IsValid() );
			Assert.IsTrue( go.WorldPosition.AlmostEqual( Vector3.Up * elevation ), "Rebuilding must not move the terrain object" );
			Assert.IsTrue( go.WorldRotation.AlmostEqual( Rotation.Identity ), "The heightfield's internal rotation must not rotate the terrain object" );
			var plateauQuery = new Vector3( 3150, 3150, elevation + 5000 );
			var overPlateau = terrain.FindClosestPoint( plateauQuery );
			Assert.AreEqual( 3150.0f, overPlateau.x, 75.0f );
			Assert.AreEqual( 3150.0f, overPlateau.y, 75.0f );
			Assert.AreEqual( elevation + 1000, overPlateau.z, 25.0f, "The plateau height is measured along world Z" );
			Assert.IsTrue( terrain.RayIntersects( new Ray( plateauQuery, Vector3.Down ), 6000, out var plateauHit ) );
			Assert.IsTrue( overPlateau.AlmostEqual( go.WorldTransform.PointToWorld( plateauHit ), 75 ), "Physics and heightmap queries must agree" );

			var overBase = terrain.FindClosestPoint( new Vector3( 800, 800, elevation + 300 ) );
			Assert.AreEqual( 800.0f, overBase.x, 75.0f );
			Assert.AreEqual( 800.0f, overBase.y, 75.0f );
			Assert.AreEqual( elevation, overBase.z, 25.0f, "The flat base follows the terrain object's elevation" );
			Assert.AreNotEqual( overPlateau, overBase );
		}

		go.Destroy();
		scene.ProcessDeletes();
	}

	static readonly Transform[] CullTransforms =
	[
		Transform.Zero,
		new( new Vector3( 100, -200, 300 ), Rotation.Identity, new Vector3( 2, 2, 4 ) ),
		new( new Vector3( 100, -200, 300 ), Rotation.From( 45, 30, 60 ), new Vector3( 2, 3, 4 ) ),
		new( new Vector3( -500, 250, 10 ), Rotation.From( -70, 140, 15 ), new Vector3( -2, 0.5f, -4 ) ),
		new( new Vector3( 300, 100, -50 ), Rotation.From( 20, -110, 35 ), new Vector3( -1.5f, 2, 3 ) ),
		new( new Vector3( 4, 8, 16 ), Rotation.From( 0, 90, 0 ), new Vector3( 0.25f, 3, 0 ) ),
	];

	static Frustum CreateCullFrustum( string view )
	{
		var camera = new Vector3( 0, 0, 100 );
		var perspective = Frustum.FromCorners( new Ray( camera, new Vector3( 1, 0.6f, 0.4f ) ), new Ray( camera, new Vector3( 1, -0.6f, 0.4f ) ),
			new Ray( camera, new Vector3( 1, -0.6f, -0.4f ) ), new Ray( camera, new Vector3( 1, 0.6f, -0.4f ) ), 1, 2000 );
		var ortho = Frustum.FromOrtho( Vector2.Zero, Vector2.One, Vector3.One, camera, Rotation.From( 10, 20, 0 ), 1500, 1, 2000 );

		// The terrain culls against a frustum scaled by r_terrain_meshlet_frustum_scale
		return view switch
		{
			"perspective" => perspective,
			"perspective scaled" => perspective.Scaled( 0.5f, camera, true ),
			"ortho" => ortho,
			"ortho scaled" => ortho.Scaled( 0.5f, camera, false ),
			_ => throw new ArgumentException( view ),
		};
	}

	/// <summary>
	/// The local cull planes should classify a box the same way the world planes classify its eight world-space corners.
	/// </summary>
	[TestMethod]
	[DataRow( "perspective" )]
	[DataRow( "perspective scaled" )]
	[DataRow( "ortho" )]
	[DataRow( "ortho scaled" )]
	public void LocalCullFrustumTestsTheTransformedBox( string view )
	{
		var random = new Random( 1234 );
		var frustum = CreateCullFrustum( view );
		Plane[] planes = [frustum.RightPlane, frustum.LeftPlane, frustum.TopPlane, frustum.BottomPlane, frustum.NearPlane, frustum.FarPlane];

		int visible = 0, hidden = 0;
		var localPlanes = new Plane[6];
		foreach ( var transform in CullTransforms )
		{
			TerrainLodSelection.ToLocalPlanes( frustum, transform, localPlanes );
			var local = new Frustum( localPlanes[1], localPlanes[0], localPlanes[2], localPlanes[3], localPlanes[4], localPlanes[5] );

			for ( int i = 0; i < 4000; i++ )
			{
				var mins = new Vector3( random.Float( -1500, 1500 ), random.Float( -1500, 1500 ), random.Float( -300, 300 ) );
				var box = new BBox( mins, mins + new Vector3( random.Float( 1, 200 ), random.Float( 1, 200 ), random.Float( 1, 200 ) ) );

				bool expected = true;
				float closest = float.MaxValue;
				foreach ( var plane in planes )
				{
					float furthest = float.MinValue;
					foreach ( var corner in box.Corners )
						furthest = MathF.Max( furthest, plane.GetDistance( transform.PointToWorld( corner ) ) );

					expected &= furthest > 0;
					closest = MathF.Min( closest, MathF.Abs( furthest ) );
				}

				// Skip boxes right on a plane, float rounding differs there
				if ( closest < 0.01f ) continue;

				Assert.AreEqual( expected, local.IsInside( box, partially: true ), $"{transform} {box}" );
				if ( expected ) visible++; else hidden++;
			}
		}

		Assert.IsTrue( visible > 1000 && hidden > 1000, $"visible {visible}, hidden {hidden}" );
	}

	/// <summary>
	/// The editor writes a terrain only when its maps changed, so every way they change has to move MapsRevision:
	/// an edit in place, a map replaced (import), a resolution change. Reading must not.
	/// </summary>
	[TestMethod]
	public void MapChangesMoveMapsRevision()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		var region = new RectInt( 0, 0, 64, 64 );

		var unchanged = storage.MapsRevision;
		terrain.UpdateCollision( Terrain.SyncFlags.Height, region );
		Assert.AreEqual( unchanged, storage.MapsRevision, "Updating collision doesn't change the maps" );

		storage.HeightMap[^1] = ushort.MaxValue;
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, region );
		Assert.AreNotEqual( unchanged, storage.MapsRevision, "An edit applied in place has to move the revision" );

		var edited = storage.MapsRevision;
		storage.HeightMap = new ushort[storage.Resolution * storage.Resolution];
		Assert.AreNotEqual( edited, storage.MapsRevision, "Replacing the heightmap (import) has to move the revision" );

		var imported = storage.MapsRevision;
		storage.ControlMap = new uint[storage.Resolution * storage.Resolution];
		Assert.AreNotEqual( imported, storage.MapsRevision, "Replacing the control map has to move the revision" );

		var painted = storage.MapsRevision;
		storage.SetResolution( 128 );
		Assert.AreNotEqual( painted, storage.MapsRevision, "A resolution change reallocates the maps" );

		// Reading the maps is not a change
		var read = storage.MapsRevision;
		_ = storage.HeightMap[0];
		_ = storage.ControlMap[0];
		Assert.AreEqual( read, storage.MapsRevision, "Reading the maps doesn't count as changing them" );

		go.Destroy();
		scene.ProcessDeletes();
	}
}
