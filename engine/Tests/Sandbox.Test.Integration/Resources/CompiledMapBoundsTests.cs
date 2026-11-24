using NativeEngine;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class CompiledMapBoundsTests
{
	const uint VisibilityBlock = 0x53565856; // 'VXVS'
	const int LightmapVersion = 8;
	const int PrecomputedVisMembers = 0x4000;
	const string BoxModel = "model.vmdl";

	string _assetsPath;
	string _folder;
	string _name;
	SceneWorld _world;
	SceneMap _map;

	string Folder => $"{_folder}/{_name}";

	[TestInitialize]
	public void Initialize()
	{
		Project.Clear();
		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();
		_folder = $"map_bounds_{Guid.NewGuid():N}";
		_name = $"map_{Guid.NewGuid():N}";
		Directory.CreateDirectory( Path.Combine( _assetsPath, _folder ) );
		FullFileSystem.AddProjectPath( "unittest", _assetsPath.ToLowerInvariant() );
		_world = new SceneWorld();
	}

	[TestCleanup]
	public void Cleanup()
	{
		if ( _map is { IsValid: true } ) _map.Delete();
		else g_pWorldRendererMgr.UnmountWorldVPK( _name );

		_world.Delete();
		Project.Clear();

		Directory.Delete( Path.Combine( _assetsPath, _folder ), true );
	}

	static void FlagResourceReferences( KeyValues3 kv )
	{
		if ( kv.IsTable() )
		{
			for ( var i = 0; i < kv.GetMemberCount(); i++ ) FlagResourceReferences( kv.GetMember( i ) );
		}
		else if ( kv.IsArray() )
		{
			for ( var i = 0; i < kv.GetArrayLength(); i++ ) FlagResourceReferences( kv.GetArrayElement( i ) );
		}
		else if ( kv.GetType_Native() == KeyValues3Type_t.KEYVALUES3_TYPE_STRING )
		{
			var value = kv.GetValueString();
			if ( value.EndsWith( ".vmdl" ) || value.EndsWith( ".vmat" ) || value.EndsWith( ".vtex" ) ) kv.SetValueResourceString( value );
		}
	}

	static byte[] Compile( JsonObject data )
	{
		var kv = EngineGlue.JsonToKeyValues3( data.ToJsonString() );
		try
		{
			FlagResourceReferences( kv );
			return kv.Save();
		}
		finally
		{
			kv.DeleteThis();
		}
	}

	static byte[] Resource( JsonObject data, ushort version, params string[] references )
	{
		var writer = new ResourceWriter { ResourceVersion = version };
		writer.SetDataBlock( Compile( data ) );
		foreach ( var reference in references ) writer.AddExternalReference( reference );
		return writer.ToArray();
	}

	static byte[] Manifest( params string[] resources )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 8 );
		w.Write( 1 );
		w.Write( 8 );
		w.Write( resources.Length );

		var position = 16 + 4 * resources.Length;
		for ( var i = 0; i < resources.Length; i++ )
		{
			w.Write( position - (16 + 4 * i) );
			position += Encoding.UTF8.GetByteCount( resources[i] ) + 1;
		}

		foreach ( var resource in resources )
		{
			w.Write( Encoding.UTF8.GetBytes( resource ) );
			w.Write( (byte)0 );
		}

		var writer = new ResourceWriter { ResourceVersion = 1 };
		writer.SetDataBlock( data.ToArray() );
		foreach ( var resource in resources ) writer.AddExternalReference( resource );
		return writer.ToArray();
	}

	static uint Crc32( byte[] data )
	{
		var crc = 0xFFFFFFFFu;
		foreach ( var b in data )
		{
			crc ^= b;
			for ( var i = 0; i < 8; i++ ) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
		}

		return ~crc;
	}

	static byte[] Vpk( Dictionary<string, byte[]> files )
	{
		var tree = new MemoryStream();
		var content = new MemoryStream();
		using var t = new BinaryWriter( tree );

		void Name( string value )
		{
			t.Write( Encoding.UTF8.GetBytes( value ) );
			t.Write( (byte)0 );
		}

		foreach ( var extension in files.GroupBy( x => Path.GetExtension( x.Key )[1..] ) )
		{
			Name( extension.Key );
			foreach ( var directory in extension.GroupBy( x => Path.GetDirectoryName( x.Key ).Replace( '\\', '/' ) ) )
			{
				Name( directory.Key );
				foreach ( var file in directory )
				{
					Name( Path.GetFileNameWithoutExtension( file.Key ) );
					t.Write( Crc32( file.Value ) );
					t.Write( (ushort)0 );
					t.Write( (ushort)0x7FFF );
					t.Write( (uint)content.Length );
					t.Write( (uint)file.Value.Length );
					t.Write( (ushort)0xFFFF );
					content.Write( file.Value );
				}

				t.Write( (byte)0 );
			}

			t.Write( (byte)0 );
		}

		t.Write( (byte)0 );

		var vpk = new MemoryStream();
		using var v = new BinaryWriter( vpk );
		v.Write( 0x55AA1234u );
		v.Write( 2 );
		v.Write( (uint)tree.Length );
		v.Write( (uint)content.Length );
		v.Write( 0 );
		v.Write( 48 );
		v.Write( 0 );
		v.Write( tree.ToArray() );
		v.Write( content.ToArray() );

		var treeHash = MD5.HashData( tree.ToArray() );
		var archiveHash = MD5.HashData( [] );
		v.Write( treeHash );
		v.Write( archiveHash );
		v.Flush();
		v.Write( MD5.HashData( vpk.ToArray() ) );
		v.Flush();
		return vpk.ToArray();
	}

	JsonObject World( int lightmaps = 0, params int[] children )
	{
		var maps = new JsonArray();
		for ( var i = 0; i < lightmaps; i++ ) maps.Add( $"{Folder}/lightmaps/irradiance.vtex" );

		return new JsonObject
		{
			["m_worldNodes"] = new JsonArray( new JsonObject
			{
				["m_nParent"] = -1,
				["m_vMinBounds"] = new JsonArray( -512, -512, -512 ),
				["m_vMaxBounds"] = new JsonArray( 512, 512, 512 ),
				["m_flMinimumDistance"] = 0,
				["m_ChildNodeIndices"] = new JsonArray( children.Select( x => (JsonNode)x ).ToArray() ),
				["m_worldNodePrefix"] = $"{Folder}/worldnodes/node000"
			} ),
			["m_worldLightingInfo"] = new JsonObject
			{
				["m_nLightmapVersionNumber"] = LightmapVersion,
				["m_nLightmapGameVersionNumber"] = 1,
				["m_bHasLightmaps"] = lightmaps > 0,
				["m_lightMaps"] = maps
			}
		};
	}

	static JsonObject BoxObject() => new()
	{
		["m_vTransform"] = new JsonArray( new JsonArray( 1, 0, 0, 0 ), new JsonArray( 0, 1, 0, 0 ), new JsonArray( 0, 0, 1, 0 ) ),
		["m_nObjectTypeFlags"] = "OBJECT_TYPE_MODEL",
		["m_renderableModel"] = BoxModel
	};

	static JsonObject Node( params JsonObject[] sceneObjects ) => new()
	{
		["m_sceneObjects"] = new JsonArray( sceneObjects )
	};

	// One leaf covering the bounds, with one region in the given cluster
	static JsonObject Visibility( out byte[] payload, uint clusters = 2, uint bytesPerCluster = 4, uint regionCluster = 0, uint firstNode = 1 )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( firstNode );
		w.Write( 0xFFFFFF01u );
		w.Write( (ulong)regionCluster );
		w.Write( ulong.MaxValue );
		w.Write( Enumerable.Repeat( (byte)0xFF, (int)(clusters * bytesPerCluster) ).ToArray() );
		payload = data.ToArray();

		static JsonObject Block( uint offset, uint count ) => new() { ["m_nOffset"] = offset, ["m_nElementCount"] = count };

		return new JsonObject
		{
			["m_nBaseClusterCount"] = clusters,
			["m_nPVSBytesPerCluster"] = bytesPerCluster,
			["m_vMinBounds"] = new JsonArray( -1024, -1024, -1024 ),
			["m_vMaxBounds"] = new JsonArray( 1024, 1024, 1024 ),
			["m_flGridSize"] = 32,
			["m_nSkyVisibilityCluster"] = 0,
			["m_nSunVisibilityCluster"] = 0,
			["m_NodeBlock"] = Block( 0, 1 ),
			["m_RegionBlock"] = Block( 8, 1 ),
			["m_EnclosedClusterListBlock"] = Block( 16, 0 ),
			["m_EnclosedClustersBlock"] = Block( 16, 0 ),
			["m_MasksBlock"] = Block( 16, 1 ),
			["m_nVisBlocks"] = Block( 24, clusters * bytesPerCluster )
		};
	}

	bool Load( JsonObject world, JsonObject node = null, JsonObject visibility = null, byte[] visibilityPayload = null, string[] nodeReferences = null )
	{
		var worldName = $"{Folder}/world.vwrld";
		var visibilityName = $"{Folder}/world_visibility.vvis";
		var nodeName = $"{Folder}/worldnodes/node000.vwnod";
		var lightmap = $"{Folder}/lightmaps/irradiance.vtex";

		string[] worldReferences = world["m_worldLightingInfo"]["m_lightMaps"].AsArray().Count > 0 ? [lightmap] : [];

		var files = new Dictionary<string, byte[]>
		{
			[$"{worldName}_c"] = Resource( world, 1, worldReferences ),
			[$"{nodeName}_c"] = Resource( node ?? Node(), 1, nodeReferences ?? [] )
		};

		if ( visibility is not null )
		{
			var writer = new ResourceWriter { ResourceVersion = 7 };
			writer.SetDataBlock( Compile( visibility ) );
			writer.RegisterAdditionalBlock( VisibilityBlock, visibilityPayload );
			files[$"{visibilityName}_c"] = writer.ToArray();
		}

		files[$"{Folder}/world.vrman_c"] = visibility is null ? Manifest( worldName ) : Manifest( worldName, visibilityName );

		File.WriteAllBytes( Path.Combine( _assetsPath, $"{Folder}.vpk" ), Vpk( files ) );
		_map = new SceneMap( _world, Folder );
		return _map.IsValid;
	}

	// The loader falls back to no visibility when it rejects the file, and two clusters is what it calls empty
	bool LoadVisibility( JsonObject visibility, byte[] payload )
	{
		Assert.IsTrue( Load( World(), null, visibility, payload ) );
		return _map.PVS.IsEmptyPVS();
	}

	int SceneObjects => _world.native.GetSceneObjectCount();

	[TestMethod]
	public void WellFormedMapLoads()
	{
		Assert.IsTrue( Load( World(), Node( BoxObject() ), nodeReferences: [BoxModel] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	public void ShippedMapLoadsWithItsVisibility()
	{
		_map = new SceneMap( _world, "maps/dev/preview_flat" );
		Assert.IsTrue( _map.IsValid );
		Assert.IsTrue( _map.PVS.IsEmptyPVS() );
		Assert.AreNotEqual( 0, SceneObjects );
	}

	[TestMethod]
	public void WellFormedVisibilityIsUsed()
	{
		var visibility = Visibility( out var payload );
		Assert.IsTrue( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void PvsBytesPerClusterLargerThanThePvsBitsIsRejected()
	{
		var visibility = Visibility( out var payload, bytesPerCluster: 4096 );
		Assert.IsFalse( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void VisibilityBlockOutsideThePayloadIsRejected()
	{
		var visibility = Visibility( out var payload );
		visibility["m_EnclosedClustersBlock"]["m_nElementCount"] = 0x40000000;
		Assert.IsFalse( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void SkyClusterOutsideTheVisibilityBitsIsRejected()
	{
		var visibility = Visibility( out var payload );
		visibility["m_nSkyVisibilityCluster"] = 0x100000;
		Assert.IsFalse( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void VisibilityNodeWithChildrenOutsideTheTreeIsRejected()
	{
		var visibility = Visibility( out var payload, firstNode: 1 << 1 );
		Assert.IsFalse( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void VisibilityRegionInUnknownClusterIsRejected()
	{
		var visibility = Visibility( out var payload, regionCluster: 5000 );
		Assert.IsFalse( LoadVisibility( visibility, payload ) );
	}

	[TestMethod]
	public void UnsortedClusterMembershipLoads()
	{
		var members = new JsonArray();
		for ( var i = 0; i < 255; i++ ) members.Add( i % 2 * 32 );

		var node = Node();
		node["m_visClusterMembership"] = members;
		node["m_aggregateSceneObjects"] = new JsonArray( new JsonObject
		{
			["m_renderableModel"] = BoxModel,
			["m_aggregateMeshes"] = new JsonArray( new JsonObject
			{
				["m_nVisClusterMemberCount"] = 255,
				["m_objectFlags"] = PrecomputedVisMembers
			} )
		} );

		Assert.IsTrue( Load( World(), node, nodeReferences: [BoxModel] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( -1 )]
	[DataRow( 0 )]
	[DataRow( int.MaxValue )]
	public void WorldNodeChildOutsideTheTreeIsRejected( int child )
	{
		Assert.IsFalse( Load( World( 0, child ) ) );
	}

	[TestMethod]
	public void MaterialOverrideForUnknownSceneObjectIsDropped()
	{
		var node = Node( BoxObject() );
		node["m_materialOverrides"] = new JsonArray( new JsonObject
		{
			["m_nSceneObjectIndex"] = 0x7FFFFFF0,
			["m_pMaterial"] = "materials/a.vmat"
		} );

		Assert.IsTrue( Load( World(), node, nodeReferences: [BoxModel, "materials/a.vmat"] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	public void MaterialOverridesForUnknownDrawCallsAreDropped()
	{
		var overrides = new JsonArray();
		for ( var i = 1; i <= 256; i++ ) overrides.Add( new JsonObject { ["m_nDrawCallIndex"] = i, ["m_pMaterial"] = "materials/a.vmat" } );

		var node = Node( BoxObject() );
		node["m_materialOverrides"] = overrides;

		Assert.IsTrue( Load( World(), node, nodeReferences: [BoxModel, "materials/a.vmat"] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	public void StreamOverrideForUnknownSceneObjectIsDropped()
	{
		var node = Node( BoxObject() );
		node["m_extraVertexStreamOverrides"] = new JsonArray( new JsonObject { ["m_nSceneObjectIndex"] = 0x7FFFFFF0 } );

		Assert.IsTrue( Load( World(), node, nodeReferences: [BoxModel] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	public void StreamOverrideForUnknownBufferIsDropped()
	{
		var node = Node( BoxObject() );
		node["m_extraVertexStreamOverrides"] = new JsonArray( new JsonObject
		{
			["m_extraBufferBinding"] = new JsonObject { ["m_hBuffer"] = 0x7FFFFFF0 }
		} );

		Assert.IsTrue( Load( World(), node, nodeReferences: [BoxModel] ) );
		Assert.AreEqual( 1, SceneObjects );
	}

	[TestMethod]
	public void MoreLightmapsThanTheBakedLightingHoldsLoads()
	{
		Assert.IsTrue( Load( World( 4096 ) ) );
	}
}
