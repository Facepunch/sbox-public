using Borealis.Source2.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Sandbox.Mounting;
using Sandbox.Resources;
using System.Text.Json.Nodes;
using ColorFormat = Borealis.Source2.Models.ColorFormat;

namespace MountingTests;

[TestClass]
public class CompiledModelMountTests
{
	class Source( Material material, Dictionary<string, byte[]> files = null ) : IModelSource
	{
		public byte[] ReadDependency( string path ) => files?.GetValueOrDefault( path );
		public Material ResolveMaterial( string path ) => material;
		public Surface ResolveSurface( uint hash ) => null;
	}

	sealed class ResolvingSource() : Source( null ), IModelDataSource
	{
		public void ResolveModelData( JsonObject data )
		{
			Assert.AreEqual( 2, (int)data["vr_carry_type"]["carry_type"] );
			data["prop_data"]["health"] = 50;
		}
	}

	static byte[] Compile( JsonObject data )
	{
		var writer = new ResourceWriter();
		writer.SetDataBlock( ResourceTests.AnimationResourceGuidTests.CompileData( data ) );
		return writer.ToArray();
	}

	[TestMethod]
	public void ResolvesModelDataAfterNativeKeyConversion()
	{
		const string keys = """
			<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
			{ prop_data = { carry_type = 2 } }
			""";
		var bytes = Compile( new JsonObject { ["m_modelInfo"] = new JsonObject { ["m_keyValueText"] = keys } } );
		var model = CompiledModel.Load( "test_keys.vmdl", bytes, new ResolvingSource() );

		Assert.AreEqual( 2, (int)JsonNode.Parse( model.GetJson( "vr_carry_type" ) )["carry_type"] );
		Assert.AreEqual( 50, (int)JsonNode.Parse( model.GetJson( "prop_data" ) )["health"] );
	}

	[TestMethod]
	public void PhysicsGroupsKeepTheirOwnSurfaceIndices()
	{
		var bytes = Compile( new JsonObject { ["m_refPhysicsData"] = new JsonArray( "a.vphys", "b.vphys" ) } );
		var groups = CompiledModel.ReadPhysics( bytes, new Source( null, new()
		{
			["a.vphys"] = Compile( new JsonObject { ["m_name"] = "a" } ),
			["b.vphys"] = Compile( new JsonObject { ["m_name"] = "b" } )
		} ) );
		CollectionAssert.AreEqual( new[] { "a", "b" }, groups.Select( group => (string)group["m_name"] ).ToArray() );

		var mesh = new Dictionary<string, object>
		{
			["m_Vertices"] = new object[] { new object[] { 0, 0, 0 }, new object[] { 1, 0, 0 }, new object[] { 0, 1, 0 } },
			["m_Triangles"] = new object[] { new Dictionary<string, object> { ["m_nIndex"] = new object[] { 0, 1, 2 } } },
			["m_Materials"] = new byte[] { 1 }
		};
		var body = new PhysicsBodyBuilder();
		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 2, surfaceOffset: 3 );
		Assert.AreEqual( (byte)4, body.Meshes.Single().Materials.Single() );

		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 2, surfaceOffset: 254 );
		Assert.AreEqual( byte.MaxValue, body.Meshes.Last().Materials.Single() );

		// Bad or unrepresentable triangle overrides must not discard the mesh.
		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 1 );
		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 2, surfaceOffset: 255 );
		mesh["m_Materials"] = new object[] { 256 };
		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 257 );
		mesh["m_Materials"] = new byte[] { 0, 1 };
		CompiledModel.AddCollisionMesh( body, mesh, surfaceCount: 2 );
		Assert.AreEqual( 6, body.Meshes.Count );
		Assert.IsTrue( body.Meshes.Skip( 2 ).All( m => m.Indices.Length == 3 && m.Materials.Length == 0 ) );
	}

	struct WeightedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.BlendIndices] public Color32 Bones;
		[VertexLayout.BlendWeight] public Color32 Weights;
	}

	[TestMethod]
	public void ImportedMeshKeepsBoneIndicesAndWeights()
	{
		var vertices = new WeightedVertex[3];
		for ( int i = 0; i < vertices.Length; i++ )
		{
			vertices[i].Position = i == 0 ? Vector3.Zero : i == 1 ? Vector3.Forward : Vector3.Up;
			vertices[i].Bones = new Color32( 1, 0, 0, 0 );
			vertices[i].Weights = new Color32( 200, 55, 0, 0 );
		}
		var material = Material.Create( "test_skin", "shaders/standard.shader" );
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer<WeightedVertex>( vertices.Length, vertices );
		VertexField[] paintLayout = [new( "COLOR", 1, ColorFormat.R8G8B8A8_UNORM, 4, 1, false, 0 )];
		byte[] paint = Enumerable.Range( 0, 24 ).Select( x => (byte)x ).ToArray();
		mesh.AddVertexStream( paintLayout, 8, paint );
		mesh.CreateIndexBuffer( 3, new int[] { 0, 1, 2 } );
		var builder = Model.Builder.AddBone( "root", Vector3.Forward * 10, Rotation.Identity );
		for ( int i = 1; i < 256; i++ )
			builder.AddBone( $"sibling_{i}", Vector3.Zero, Rotation.Identity, "root" );
		builder.AddBone( "child", Vector3.Up, Rotation.Identity, "root" );
		// Byte index 1 addresses the second palette entry, model bone 256.
		mesh.Buffers.BonePalette = [0, 256];
		var source = builder.AddMesh( mesh ).Create();
		var bytes = source.SaveToVmdl();
		var dependencies = new Source( material );
		var draw = CompiledModel.Read( bytes, dependencies ).Draws.Single();
		Assert.AreEqual( Vector3.Forward, draw.GetPosition( draw.GetIndex( 1 ) ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => draw.GetIndex( draw.IndexCount ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => draw.GetPosition( -1 ) );

		var model = CompiledModel.Load( "test_skin.vmdl", bytes, dependencies );
		var imported = ModelFile.Read( model.SaveToVmdl(), null );
		var originalFile = ModelFile.Read( bytes, null );
		CollectionAssert.AreEqual( originalFile.Skeleton.Positions.ToArray(), imported.Skeleton.Positions.ToArray() );
		CollectionAssert.AreEqual( new[] { 0, 256 }, imported.MeshBoneToModelBone( 0 ) );
		var saved = imported.Meshes.Single();
		Assert.AreEqual( "child", saved.Bones[1].Name );
		// The renderer interleaves the two saved streams into a third buffer for this draw.
		Assert.AreEqual( 2, saved.DrawCalls.Single().VertexBuffers.Single().Buffer );
		var paintBuffer = saved.VertexBuffers[1];
		Assert.AreEqual( 8, paintBuffer.Stride );
		CollectionAssert.AreEqual( paintLayout, paintBuffer.Fields );
		CollectionAssert.AreEqual( paint, paintBuffer.Data );
		var buffer = saved.VertexBuffers[0];
		var original = originalFile.Meshes.Single().VertexBuffers[0];
		Assert.AreEqual( original.Stride, buffer.Stride );
		CollectionAssert.AreEqual( original.Fields, buffer.Fields );
		CollectionAssert.AreEqual( original.Data, buffer.Data );
		var bones = buffer.Find( "BLENDINDICES" ).Value;
		var weights = buffer.Find( "BLENDWEIGHT" ).Value;
		for ( int i = 0; i < buffer.Count; i++ )
		{
			var row = buffer.Data.AsSpan( i * buffer.Stride, buffer.Stride );
			Assert.AreEqual( (byte)1, row[bones.Offset] );
			Assert.AreEqual( (byte)200, row[weights.Offset] );
			Assert.AreEqual( (byte)55, row[weights.Offset + 1] );
		}
	}

	struct EightWeightVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.BlendIndices] public ulong Bones;
		[VertexLayout.BlendWeight] public ulong Weights;
	}

	[TestMethod]
	public void PackedSkinningKeepsAllEightPairs()
	{
		var material = Material.Create( "eight_weights", "shaders/standard.shader" );
		var mesh = new Mesh( material );
		var vertices = new EightWeightVertex[3];
		for ( int i = 0; i < vertices.Length; ++i )
		{
			vertices[i].Position = i == 0 ? Vector3.Zero : i == 1 ? Vector3.Forward : Vector3.Up;
			vertices[i].Bones = 0x0706050403020100;
			vertices[i].Weights = 0x500A3C0A1E142805;
		}
		mesh.CreateVertexBuffer<EightWeightVertex>( vertices.Length, vertices );
		mesh.CreateIndexBuffer( 3, new int[] { 0, 1, 2 } );
		var builder = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity );
		for ( int i = 1; i < 8; ++i )
			builder.AddBone( $"bone_{i}", Vector3.Zero, Rotation.Identity, "root" );

		var bytes = builder.AddMesh( mesh ).Create().SaveToVmdl();
		var model = CompiledModel.Load( "eight_weights.vmdl", bytes, new Source( material ) );
		var saved = ModelFile.Read( model.SaveToVmdl(), null ).Meshes.Single();
		Assert.AreEqual( 8, saved.BoneWeightCount );
		var buffer = saved.VertexBuffers.Single();
		var indices = buffer.Find( "BLENDINDICES" ).Value;
		var weights = buffer.Find( "BLENDWEIGHT" ).Value;
		Assert.AreEqual( ColorFormat.R16G16B16A16_UINT, indices.Format );
		Assert.AreEqual( ColorFormat.R16G16B16A16_UNORM, weights.Format );
		Assert.AreEqual( vertices[0].Bones, BitConverter.ToUInt64( buffer.Data, indices.Offset ) );
		Assert.AreEqual( vertices[0].Weights, BitConverter.ToUInt64( buffer.Data, weights.Offset ) );
	}

	[TestMethod]
	public void ImportedModelKeepsWeightedAttachmentsAndBoneConstraints()
	{
		var material = Material.Create( "test_constraints", "shaders/standard.shader" );
		var mesh = new Mesh( material );
		WeightedVertex[] vertices = [
			new() { Position = Vector3.Zero, Weights = new Color32( 255, 0, 0, 0 ) },
			new() { Position = Vector3.Forward, Weights = new Color32( 255, 0, 0, 0 ) },
			new() { Position = Vector3.Up, Bones = new Color32( 1, 0, 0, 0 ), Weights = new Color32( 255, 0, 0, 0 ) }
		];
		mesh.CreateVertexBuffer<WeightedVertex>( vertices.Length, vertices );
		mesh.CreateIndexBuffer( 3, new int[] { 0, 1, 2 } );
		var builder = Model.Builder.AddMesh( mesh )
			.AddBone( "root", Vector3.Zero, Rotation.Identity )
			.AddBone( "child", Vector3.Up * 8, Rotation.Identity, "root" )
			.AddPoseConstraint( "root", "child", [new( Rotation.Identity, Vector3.Up * 8, Rotation.Identity, 45 )] );
		builder.AddAttachment( "origin", Vector3.Left, Rotation.Identity );
		var source = builder.CreateInternal( native =>
		{
			native.AddRunTimeAttachment( "weighted", "root", Vector3.Zero, Rotation.Identity, 0.25f, true );
			native.AddRunTimeAttachment( "weighted", "child", Vector3.Zero, Rotation.Identity, 0.75f, true );
		} );
		var model = CompiledModel.Load( "test_constraints.vmdl", source.SaveToVmdl(), new Source( material ) );
		var constraints = model.GetJson( "BoneConstraintList" );
		Assert.IsNotNull( constraints );
		Assert.AreEqual( source.GetJson( "BoneConstraintList" ), constraints );
		Assert.AreEqual( 2, model.Attachments.Count );
		Assert.IsNull( model.Attachments.Get( "origin" ).Bone );
		var attachment = model.native.GetAttachment( model.Attachments.Get( "weighted" ).Index );
		Assert.AreEqual( 2, (int)attachment.m_nInfluences );
		Assert.IsTrue( attachment.m_bIgnoreRotation );
		var world = new SceneWorld();
		try
		{
			var instance = new SceneModel( world, model, Transform.Zero );
			instance.Update( 0 );
			Assert.AreEqual( 6f, instance.GetAttachment( "weighted" ).Value.Position.z, 0.001f );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void LegacyRagdollUsesPassiveFrictionOnlyForZeroSpeedMotors()
	{
		var builder = Model.Builder;
		builder.AddBody( 1 ).AddSphere( new Sphere( Vector3.Zero, 1 ) );
		builder.AddBody( 1 ).AddSphere( new Sphere( Vector3.Zero, 1 ) );
		var joint = new Dictionary<string, object>
		{
			["m_nType"] = (int)PhysicsJointType.QUAT_ORTHOTWIST_JOINT,
			["m_nBody1"] = 0,
			["m_nBody2"] = 1,
			["m_bEnableLinearMotor"] = true,
			["m_bEnableAngularMotor"] = true,
			["m_flMaxForce"] = 157f,
			["m_flMaxTorque"] = 845f
		};
		VmdlImporter.AddJoint( builder, joint, 0, 2 );
		joint["m_vAngularTargetVelocity"] = new object[] { 0f, 0f, 1f };
		VmdlImporter.AddJoint( builder, joint, 0, 2 );
		joint.Remove( "m_vAngularTargetVelocity" );
		joint["m_flMaxForce"] = 5e-18f;
		VmdlImporter.AddJoint( builder, joint, 0, 2 );
		joint["m_flMaxForce"] = 157f;
		joint["m_flFriction"] = 0f;
		VmdlImporter.AddJoint( builder, joint, 0, 2 );
		joint["m_nFlags"] = 1; // World anchor
		VmdlImporter.AddJoint( builder, joint, 0, 2 );

		var joints = builder.Create().Physics.Joints;
		Assert.AreEqual( 4, joints.Count );
		Assert.IsFalse( joints[0].EnableAngularMotor );
		Assert.IsFalse( joints[0].EnableLinearMotor );
		Assert.IsTrue( joints[1].EnableAngularMotor );
		Assert.IsTrue( joints[2].EnableAngularMotor );
		Assert.IsTrue( joints[3].EnableAngularMotor );
	}

	[TestMethod]
	public async Task LoadsPackagedModelThroughMount()
	{
		var assemblyPath = Environment.GetEnvironmentVariable( "SBOX_TEST_MOUNT_ASSEMBLY" );
		var root = Environment.GetEnvironmentVariable( "SBOX_TEST_MOUNT_ROOT" );
		var path = Environment.GetEnvironmentVariable( "SBOX_TEST_MOUNT_MODEL" );
		if ( string.IsNullOrEmpty( assemblyPath ) || string.IsNullOrEmpty( root ) || string.IsNullOrEmpty( path ) )
			Assert.Inconclusive( "Set SBOX_TEST_MOUNT_ASSEMBLY, SBOX_TEST_MOUNT_ROOT and SBOX_TEST_MOUNT_MODEL to exercise a locally installed game." );

		var assembly = Assembly.LoadFrom( assemblyPath );
		using var context = new MountedResourceTestContext();
		using var host = new MountHost( new Configuration { IsDedicatedServer = true } );
		var ident = new Uri( path ).Host;
		Assert.IsNull( Sandbox.Mounting.Directory.Get( ident ), $"A mount for {ident} is already loaded. Run this test without auto-loading the package." );
		Sandbox.Mounting.Directory.AddAssembly( assembly );
		try
		{
			var mount = Sandbox.Mounting.Directory.Get( ident );
			Assert.AreSame( assembly, mount?.GetType().Assembly );
			mount.Config.Path = root;
			mount.InitializeInternal( host );
			await mount.MountInternal();
			Assert.IsTrue( mount.IsMounted );
			var elapsed = Stopwatch.StartNew();
			var model = Model.Load( path );
			elapsed.Stop();
			Assert.IsTrue( model is { IsValid: true, IsError: false } );
			Assert.IsTrue( model.IsProcedural );
			var geometry = model.ReadRenderModel( null );
			Assert.IsTrue( model.GetVertices().Length > 0 );
			Assert.IsTrue( model.GetIndices().Length > 0 );
			Assert.AreEqual( geometry.Meshes.Count, model.MeshCount );
			Assert.AreEqual( model.MeshCount, model.MeshInfo.Meshes.Length );
			Assert.AreEqual( geometry.Meshes.Sum( mesh => mesh.TriangleCount ), model.MeshInfo.TotalTriangles );
			Assert.AreSame( model, Model.Load( path ) );

			if ( path.EndsWith( "/ctm_diver_varianta.vmdl", StringComparison.OrdinalIgnoreCase ) )
			{
				Assert.AreEqual( 19, model.GetHitboxSet( "cstrike" ).All.Count );
				CollectionAssert.Contains( model.Morphs.Names, "eye_blink" );
			}
			if ( path.EndsWith( "/gman.vmdl", StringComparison.OrdinalIgnoreCase ) && new Uri( path ).Host == "hlalyx" )
			{
				CollectionAssert.Contains( model.Morphs.Names, "jawSideways" );
				var sets = geometry.Meshes.Select( mesh => mesh.Morphs ).Where( set => set is not null ).ToArray();
				Assert.IsTrue( sets.Length > 1 );
				foreach ( var group in sets.GroupBy( set => set.TextureAtlas, StringComparer.OrdinalIgnoreCase ) )
				{
					Assert.IsFalse( string.IsNullOrEmpty( group.Key ) );
					var atlas = group.First().AtlasFile;
					Assert.IsNotNull( atlas );
					foreach ( var set in group )
					{
						Assert.AreSame( atlas, set.AtlasFile );
						Assert.IsTrue( set.Morphs.Count > 0 );
					}
				}
			}
			Console.WriteLine( $"First Model.Load for {path} including dependencies: {elapsed.Elapsed.TotalMilliseconds:F2} ms" );
		}
		finally
		{
			Sandbox.Mounting.Directory.RemoveAssembly( assembly );
		}
	}
}
