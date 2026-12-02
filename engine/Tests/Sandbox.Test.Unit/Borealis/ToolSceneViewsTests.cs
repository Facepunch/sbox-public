using Editor;
using System;
using System.Runtime.InteropServices;

namespace BorealisTests;

/// <summary>
/// The hand-over from a native tool scene view (<c>ToolSceneManagedRender_t</c>, src/public/toolscene/toolscene.h) to
/// <see cref="ToolSceneViews"/>, which draws it on Borealis.Vulkan.
/// </summary>
[TestClass]
public class ToolSceneViewsTests
{
	/// <summary>
	/// The request is laid out as native lays it out (x64): a size or offset changed on one side only reads garbage.
	/// </summary>
	[TestMethod]
	public void RequestMatchesNativeLayout()
	{
		Assert.AreEqual( 496, Marshal.SizeOf<ToolSceneViews.Request>() );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Window ) ) );
		Assert.AreEqual( 80, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Width ) ) );
		Assert.AreEqual( 112, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.FovX ) ) );
		Assert.AreEqual( 132, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Background ) ) );
		Assert.AreEqual( 152, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Pixels ) ) );
		Assert.AreEqual( 164, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Handled ) ) );
		Assert.AreEqual( 168, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Reserved0 ) ) );
		Assert.AreEqual( 176, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Reserved ) ) );
		Assert.AreEqual( 184, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.ScreenSpaceWorld ) ) );
		Assert.AreEqual( 188, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.ToolsVisMode ) ) );
		Assert.AreEqual( 192, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.DrawFlags ) ) );
		Assert.AreEqual( 200, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.SkyboxWorldCount ) ) );
		Assert.AreEqual( 220, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.SkyboxOrigin ) ) );
		Assert.AreEqual( 244, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.SkyboxScale ) ) );
		Assert.AreEqual( 248, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.GradientFog ) ) );
		Assert.AreEqual( 300, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.CubemapFog ) ) );
		Assert.AreEqual( 332, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.CubemapFogOrigin ) ) );
		Assert.AreEqual( 360, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.CubemapFogTexture ) ) );
		Assert.AreEqual( 368, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.VolumetricFog ) ) );
		Assert.AreEqual( 400, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.GetHud ) ) );
		Assert.AreEqual( 408, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.Hud ) ) );
		Assert.AreEqual( 416, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.RaytracedImage ) ) );
		Assert.AreEqual( 424, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.RaytracedWidth ) ) );
		Assert.AreEqual( 436, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.RaytracedScale ) ) );
		Assert.AreEqual( 440, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.StatusText ) ) );
		Assert.AreEqual( 448, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.OverlayTexture ) ) );
		Assert.AreEqual( 456, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.OverlayPixels ) ) );
		Assert.AreEqual( 476, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.OverlayChannel ) ) );
		Assert.AreEqual( 480, (int)Marshal.OffsetOf<ToolSceneViews.Request>( nameof( ToolSceneViews.Request.OverlayRect ) ) );

		// ToolSceneText_t
		Assert.AreEqual( 48, Marshal.SizeOf<ToolSceneViews.Text>() );
		Assert.AreEqual( 8, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.World ) ) );
		Assert.AreEqual( 20, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.Position ) ) );
		Assert.AreEqual( 28, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.LineHeight ) ) );
		Assert.AreEqual( 32, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.Justification ) ) );
		Assert.AreEqual( 36, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.MaxDistance ) ) );
		Assert.AreEqual( 40, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.Color ) ) );
		Assert.AreEqual( 44, (int)Marshal.OffsetOf<ToolSceneViews.Text>( nameof( ToolSceneViews.Text.InWorld ) ) );

		// ToolSceneGeometry_t and ColoredVertex_t
		Assert.AreEqual( 40, Marshal.SizeOf<ToolSceneViews.Geometry>() );
		Assert.AreEqual( 24, (int)Marshal.OffsetOf<ToolSceneViews.Geometry>( nameof( ToolSceneViews.Geometry.Attributes ) ) );
		Assert.AreEqual( 32, (int)Marshal.OffsetOf<ToolSceneViews.Geometry>( nameof( ToolSceneViews.Geometry.LayerMatchId ) ) );
		Assert.AreEqual( 56, Marshal.SizeOf<ToolSceneViews.ToolVertex>() );
		Assert.AreEqual( 52, (int)Marshal.OffsetOf<ToolSceneViews.ToolVertex>( nameof( ToolSceneViews.ToolVertex.Color ) ) );

		// ToolHudManagedItem_t (src/public/toolutils2/toolhud.h)
		Assert.AreEqual( 64, Marshal.SizeOf<ToolSceneViews.HudItem>() );
		Assert.AreEqual( 32, (int)Marshal.OffsetOf<ToolSceneViews.HudItem>( nameof( ToolSceneViews.HudItem.Pixels ) ) );
		Assert.AreEqual( 40, (int)Marshal.OffsetOf<ToolSceneViews.HudItem>( nameof( ToolSceneViews.HudItem.Caption ) ) );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneViews.HudItem>( nameof( ToolSceneViews.HudItem.CaptionAnchor ) ) );
		Assert.AreEqual( 60, (int)Marshal.OffsetOf<ToolSceneViews.HudItem>( nameof( ToolSceneViews.HudItem.TextHeight ) ) );
	}

	/// <summary>
	/// <c>IToolSceneHost</c> (src/public/toolscene/itoolscenehost.h) is laid out as native lays it out (x64), and is made once:
	/// native modules keep its address.
	/// </summary>
	[TestMethod]
	public unsafe void HostTableMatchesNativeLayout()
	{
		Assert.AreEqual( 192, Marshal.SizeOf<ToolSceneHost.Table>() );
		Assert.AreEqual( 8, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.AddOverlay ) ) );
		Assert.AreEqual( 16, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.RemoveOverlay ) ) );
		Assert.AreEqual( 24, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateMeshObject ) ) );
		Assert.AreEqual( 32, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetMeshObjectState ) ) );
		Assert.AreEqual( 40, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetMesh ) ) );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.DeleteMeshObject ) ) );
		Assert.AreEqual( 56, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateModel ) ) );
		Assert.AreEqual( 64, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetModelState ) ) );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetModelMaterials ) ) );
		Assert.AreEqual( 80, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetModelBones ) ) );
		Assert.AreEqual( 88, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetModelFlex ) ) );
		Assert.AreEqual( 96, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetModelVertexStreams ) ) );
		Assert.AreEqual( 104, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.DeleteModel ) ) );
		Assert.AreEqual( 112, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateLight ) ) );
		Assert.AreEqual( 120, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetLight ) ) );
		Assert.AreEqual( 128, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateEnvMap ) ) );
		Assert.AreEqual( 136, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateLightProbeVolume ) ) );
		Assert.AreEqual( 144, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateSky ) ) );
		Assert.AreEqual( 152, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.SetSky ) ) );
		Assert.AreEqual( 160, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.DeleteLighting ) ) );
		Assert.AreEqual( 168, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.CreateWorld ) ) );
		Assert.AreEqual( 176, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.DestroyWorld ) ) );
		Assert.AreEqual( 184, (int)Marshal.OffsetOf<ToolSceneHost.Table>( nameof( ToolSceneHost.Table.EndFrame ) ) );
		Assert.AreEqual( 6, ToolSceneHost.Table.CurrentVersion );

		var table = ToolSceneHost.Get();
		Assert.IsTrue( table == ToolSceneHost.Get() );
		Assert.AreEqual( ToolSceneHost.Table.CurrentVersion, table->Version );
		Assert.IsTrue( table->AddOverlay != null );
		Assert.IsTrue( table->RemoveOverlay != null );
		Assert.IsTrue( table->CreateMeshObject != null );
		Assert.IsTrue( table->SetMeshObjectState != null );
		Assert.IsTrue( table->SetMesh != null );
		Assert.IsTrue( table->DeleteMeshObject != null );
		Assert.IsTrue( table->CreateModel != null );
		Assert.IsTrue( table->SetModelState != null );
		Assert.IsTrue( table->SetModelMaterials != null );
		Assert.IsTrue( table->SetModelBones != null );
		Assert.IsTrue( table->SetModelFlex != null );
		Assert.IsTrue( table->SetModelVertexStreams != null );
		Assert.IsTrue( table->DeleteModel != null );
		Assert.IsTrue( table->CreateLight != null );
		Assert.IsTrue( table->SetLight != null );
		Assert.IsTrue( table->CreateEnvMap != null );
		Assert.IsTrue( table->CreateLightProbeVolume != null );
		Assert.IsTrue( table->CreateSky != null );
		Assert.IsTrue( table->SetSky != null );
		Assert.IsTrue( table->DeleteLighting != null );
		Assert.IsTrue( table->CreateWorld != null );
		Assert.IsTrue( table->DestroyWorld != null );
		Assert.IsTrue( table->EndFrame != null );
	}

	/// <summary>
	/// A tool light (<c>ToolSceneLight_t</c>: <c>LightDesc_t</c> field for field <see cref="SceneLight.LightDescription"/>,
	/// then whether it's on), envmap (<c>ToolSceneEnvMap_t</c>), light probe volume (<c>ToolSceneLightProbeVolume_t</c>) and
	/// sky (<c>ToolSceneSky_t</c>) are laid out as native lays them out (x64).
	/// </summary>
	[TestMethod]
	public void LightingObjectsMatchNativeLayout()
	{
		Assert.AreEqual( 188, Marshal.SizeOf<SceneLight.LightDescription>() );
		Assert.AreEqual( 116, (int)Marshal.OffsetOf<SceneLight.LightDescription>( nameof( SceneLight.LightDescription.LightSourceSize1 ) ) );
		Assert.AreEqual( 128, (int)Marshal.OffsetOf<SceneLight.LightDescription>( nameof( SceneLight.LightDescription.Position ) ) );
		Assert.AreEqual( 164, (int)Marshal.OffsetOf<SceneLight.LightDescription>( nameof( SceneLight.LightDescription.Flags ) ) );
		Assert.AreEqual( 180, (int)Marshal.OffsetOf<SceneLight.LightDescription>( nameof( SceneLight.LightDescription.LightModulatorOffset ) ) );
		Assert.AreEqual( 192, Marshal.SizeOf<ToolSceneHost.Light>() );
		Assert.AreEqual( 188, (int)Marshal.OffsetOf<ToolSceneHost.Light>( nameof( ToolSceneHost.Light.RenderingEnabled ) ) );

		Assert.AreEqual( 112, Marshal.SizeOf<ToolSceneHost.EnvMap>() );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.BoxProjectMins ) ) );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.Color ) ) );
		Assert.AreEqual( 84, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.Feathering ) ) );
		Assert.AreEqual( 88, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.ProjectionMode ) ) );
		Assert.AreEqual( 96, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.InfiniteBounds ) ) );
		Assert.AreEqual( 104, (int)Marshal.OffsetOf<ToolSceneHost.EnvMap>( nameof( ToolSceneHost.EnvMap.Texture ) ) );

		Assert.AreEqual( 136, Marshal.SizeOf<ToolSceneHost.LightProbeVolume>() );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.BoxMins ) ) );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.Handshake ) ) );
		Assert.AreEqual( 84, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.LightGroupCount ) ) );
		Assert.AreEqual( 88, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.LightGroups ) ) );
		Assert.AreEqual( 96, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.Texture ) ) );
		Assert.AreEqual( 112, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.ScalarsTexture ) ) );
		Assert.AreEqual( 120, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.SelectionTexture ) ) );
		Assert.AreEqual( 124, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.SelectionChecker ) ) );
		Assert.AreEqual( 128, (int)Marshal.OffsetOf<ToolSceneHost.LightProbeVolume>( nameof( ToolSceneHost.LightProbeVolume.SelectionBoard ) ) );

		Assert.AreEqual( 96, Marshal.SizeOf<ToolSceneHost.Sky>() );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.Sky>( nameof( ToolSceneHost.Sky.Tint ) ) );
		Assert.AreEqual( 60, (int)Marshal.OffsetOf<ToolSceneHost.Sky>( nameof( ToolSceneHost.Sky.FogType ) ) );
		Assert.AreEqual( 64, (int)Marshal.OffsetOf<ToolSceneHost.Sky>( nameof( ToolSceneHost.Sky.FogMinStart ) ) );
		Assert.AreEqual( 80, (int)Marshal.OffsetOf<ToolSceneHost.Sky>( nameof( ToolSceneHost.Sky.RenderingEnabled ) ) );
		Assert.AreEqual( 88, (int)Marshal.OffsetOf<ToolSceneHost.Sky>( nameof( ToolSceneHost.Sky.Material ) ) );
	}

	/// <summary>
	/// The host makes no lighting object in a world it doesn't know (a native world with no managed twin), as it makes no
	/// overlay or model there.
	/// </summary>
	[TestMethod]
	public unsafe void HostMakesNoLightingInAMissingWorld()
	{
		var table = ToolSceneHost.Get();
		var light = new ToolSceneHost.Light { Description = SceneLight.NewDescription( SceneLight.TypePoint ), RenderingEnabled = 1 };
		Assert.AreEqual( 0, table->CreateLight( -5, &light ) );
		var envMap = new ToolSceneHost.EnvMap { RenderingEnabled = 1 };
		Assert.AreEqual( 0, table->CreateEnvMap( -5, &envMap ) );
		var volume = new ToolSceneHost.LightProbeVolume { RenderingEnabled = 1 };
		Assert.AreEqual( 0, table->CreateLightProbeVolume( -5, &volume ) );
		var sky = new ToolSceneHost.Sky { RenderingEnabled = 1 };
		Assert.AreEqual( 0, table->CreateSky( -5, &sky ) );

		// Unknown handles are ignored
		table->SetLight( 123456, &light );
		table->SetSky( 123456, &sky );
		table->DeleteLighting( 123456 );
	}

	/// <summary>
	/// Hammer's selection checkerboard for a probe volume alternates its two colours cell by cell in all three directions,
	/// the same in each of its six ambient cube layers, as native's <c>LightProbeVolumeDebugColors</c> texture did.
	/// </summary>
	[TestMethod]
	public void SelectionCheckerboardAlternatesCells()
	{
		const uint checker = 0x11223344, board = 0xAABBCCDD;
		const int cells = 4;
		var pixels = ToolLighting.SelectionPixels( checker, board, cells );
		Assert.AreEqual( cells * cells * cells * 6 * 4, pixels.Length );

		var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( pixels );
		for ( int layer = 0; layer < 6; layer++ )
			for ( int z = 0; z < cells; z++ )
				for ( int y = 0; y < cells; y++ )
					for ( int x = 0; x < cells; x++ )
					{
						var texel = texels[((layer * cells + z) * cells + y) * cells + x];
						Assert.AreEqual( ((x + y + z) & 1) == 0 ? checker : board, texel );
					}

		// RGBA8 in memory order, as native's bytes
		Assert.AreEqual( 0x44, pixels[0] );
		Assert.AreEqual( 0x11, pixels[3] );
	}

	/// <summary>
	/// A model object's state (<c>ToolSceneModelState_t</c>), its bones (<c>CTransform</c>) and extra vertex streams
	/// (<c>ToolSceneVertexStream_t</c>) are laid out as native lays them out (x64).
	/// </summary>
	[TestMethod]
	public void ModelObjectMatchesNativeLayout()
	{
		Assert.AreEqual( 120, Marshal.SizeOf<ToolSceneHost.ModelState>() );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.Flags ) ) );
		Assert.AreEqual( 56, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.MeshGroupMask ) ) );
		Assert.AreEqual( 64, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.Tint ) ) );
		Assert.AreEqual( 80, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.LightingOrigin ) ) );
		Assert.AreEqual( 92, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.HasLightingOrigin ) ) );
		Assert.AreEqual( 96, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.LayerMatchId ) ) );
		Assert.AreEqual( 100, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.Lod ) ) );
		Assert.AreEqual( 104, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.RenderingEnabled ) ) );
		Assert.AreEqual( 108, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.Batchable ) ) );
		Assert.AreEqual( 112, (int)Marshal.OffsetOf<ToolSceneHost.ModelState>( nameof( ToolSceneHost.ModelState.MaterialGroup ) ) );

		Assert.AreEqual( 32, Marshal.SizeOf<ToolSceneHost.Bone>() );
		Assert.AreEqual( 12, (int)Marshal.OffsetOf<ToolSceneHost.Bone>( nameof( ToolSceneHost.Bone.Scale ) ) );
		Assert.AreEqual( 16, (int)Marshal.OffsetOf<ToolSceneHost.Bone>( nameof( ToolSceneHost.Bone.Rotation ) ) );

		Assert.AreEqual( 32, Marshal.SizeOf<ToolSceneHost.VertexStream>() );
		Assert.AreEqual( 8, (int)Marshal.OffsetOf<ToolSceneHost.VertexStream>( nameof( ToolSceneHost.VertexStream.Name ) ) );
		Assert.AreEqual( 20, (int)Marshal.OffsetOf<ToolSceneHost.VertexStream>( nameof( ToolSceneHost.VertexStream.VertexCount ) ) );
		Assert.AreEqual( 24, (int)Marshal.OffsetOf<ToolSceneHost.VertexStream>( nameof( ToolSceneHost.VertexStream.Vertices ) ) );
	}

	/// <summary>
	/// A native <c>matrix3x4_t</c> (axes in its columns, position in the last) becomes the transform it places by: position,
	/// rotation and per-axis scale, a mirrored one with its x scale negative.
	/// </summary>
	[TestMethod]
	public void ModelTransformFromNativeMatrix()
	{
		var expected = new Transform( new Vector3( 10, -20, 30 ), Rotation.From( 10, 70, -30 ), new Vector3( 2, 3, 4 ) );
		var matrix = Matrix3x4.From( expected );
		var transform = ToolModels.ToTransform( matrix );
		Assert.AreEqual( 0, transform.Position.Distance( expected.Position ), 1e-3f );
		Assert.AreEqual( 0, transform.Scale.Distance( expected.Scale ), 1e-3f );
		Assert.AreEqual( 0, transform.Rotation.Distance( expected.Rotation ), 0.1f );

		var point = new Vector3( 1, 2, 3 );
		Assert.AreEqual( 0, transform.PointToWorld( point ).Distance( expected.PointToWorld( point ) ), 1e-3f );

		var mirrored = new Transform( Vector3.Zero, Rotation.Identity, new Vector3( -1, 1, 1 ) );
		var back = ToolModels.ToTransform( Matrix3x4.From( mirrored ) );
		Assert.AreEqual( 0, back.PointToWorld( point ).Distance( mirrored.PointToWorld( point ) ), 1e-3f );

		var empty = ToolModels.ToTransform( default );
		Assert.AreEqual( Vector3.Zero, empty.Position );
	}

	/// <summary>
	/// <c>ToolSceneMesh_t</c> is laid out as native lays it out (x64).
	/// </summary>
	[TestMethod]
	public void MeshMatchesNativeLayout()
	{
		Assert.AreEqual( 80, Marshal.SizeOf<ToolSceneHost.Mesh>() );
		Assert.AreEqual( 16, (int)Marshal.OffsetOf<ToolSceneHost.Mesh>( nameof( ToolSceneHost.Mesh.VertexCount ) ) );
		Assert.AreEqual( 32, (int)Marshal.OffsetOf<ToolSceneHost.Mesh>( nameof( ToolSceneHost.Mesh.VertsPerPrimitive ) ) );
		Assert.AreEqual( 60, (int)Marshal.OffsetOf<ToolSceneHost.Mesh>( nameof( ToolSceneHost.Mesh.Color ) ) );
		Assert.AreEqual( 64, (int)Marshal.OffsetOf<ToolSceneHost.Mesh>( nameof( ToolSceneHost.Mesh.Material ) ) );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneHost.Mesh>( nameof( ToolSceneHost.Mesh.Attributes ) ) );
	}

	/// <summary>
	/// <c>ToolSceneMeshObjectState_t</c> is laid out as native lays it out (x64), and the host makes no mesh object in a world
	/// it doesn't know and ignores handles that aren't mesh objects.
	/// </summary>
	[TestMethod]
	public unsafe void MeshObjectStateMatchesNativeLayout()
	{
		Assert.AreEqual( 104, Marshal.SizeOf<ToolSceneHost.MeshObjectState>() );
		Assert.AreEqual( 48, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.Flags ) ) );
		Assert.AreEqual( 56, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.Tint ) ) );
		Assert.AreEqual( 72, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.BoundsMin ) ) );
		Assert.AreEqual( 84, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.BoundsMax ) ) );
		Assert.AreEqual( 96, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.LayerMatchId ) ) );
		Assert.AreEqual( 100, (int)Marshal.OffsetOf<ToolSceneHost.MeshObjectState>( nameof( ToolSceneHost.MeshObjectState.RenderingEnabled ) ) );

		var table = ToolSceneHost.Get();
		var state = new ToolSceneHost.MeshObjectState { RenderingEnabled = 1 };
		var count = ToolMeshes.ObjectCount;
		Assert.AreEqual( 0, table->CreateMeshObject( -5, &state ) );
		Assert.AreEqual( count, ToolMeshes.ObjectCount );

		var missed = ToolSceneHost.MeshesMissed;
		table->SetMeshObjectState( 123456, &state );
		table->SetMesh( 123456, null );
		table->DeleteMeshObject( 123456 );
		Assert.AreEqual( missed + 1, ToolSceneHost.MeshesMissed );
	}

	/// <summary>
	/// A native tool's world is a managed one native code keeps by handle: made by the host, found by its handle (as the
	/// views' requests carry it), destroyed with what's in it, and forgotten after.
	/// </summary>
	[TestMethod]
	public unsafe void HostMakesAndDestroysToolWorlds()
	{
		var table = ToolSceneHost.Get();
		var count = ToolSceneHost.WorldCount;
		var name = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8( "test world" );
		var handle = table->CreateWorld( name );
		System.Runtime.InteropServices.Marshal.FreeCoTaskMem( name );
		Assert.AreNotEqual( 0, handle );
		Assert.AreEqual( count + 1, ToolSceneHost.WorldCount );

		var world = Sandbox.HandleIndex.Get<SceneWorld>( handle );
		Assert.IsNotNull( world );
		Assert.IsTrue( world.IsValid() );
		Assert.AreEqual( handle, world.ToolHandle );

		table->EndFrame();
		table->DestroyWorld( handle );
		Assert.IsFalse( world.IsValid() );
		Assert.AreEqual( count, ToolSceneHost.WorldCount );
		Assert.IsNull( Sandbox.HandleIndex.Get<SceneWorld>( handle ) );

		// Again, or a handle that was never a world: nothing
		table->DestroyWorld( handle );
		table->DestroyWorld( 123456 );
	}

	/// <summary>A native vertex as a tool lays it out: position, normal, a float2 texture coordinate, RGBA8 colour.</summary>
	[StructLayout( LayoutKind.Sequential )]
	struct NativeVertex
	{
		public Vector3 Position;
		public Vector3 Normal;
		public Vector2 TexCoord;
		public Color32 Color;
	}

	static unsafe ToolMeshes.Entry ReadMesh( NativeVertex[] vertices, ushort[] indices, int vertsPerPrimitive, bool withNormal = true )
	{
		fixed ( NativeVertex* v = vertices )
		fixed ( ushort* i = indices )
		{
			var mesh = new ToolSceneHost.Mesh
			{
				Vertices = (IntPtr)v,
				Indices = indices is null ? IntPtr.Zero : (IntPtr)i,
				VertexCount = vertices.Length,
				VertexSize = sizeof( NativeVertex ),
				IndexCount = indices?.Length ?? 0,
				IndexSize = 2,
				VertsPerPrimitive = vertsPerPrimitive,
				Position = 0,
				Normal = withNormal ? 12 : -1,
				Tangent = -1,
				TexCoord = 24,
				TexCoordSize = 2,
				Color = 32,
			};
			return ToolMeshes.Read( &mesh, null );
		}
	}

	static readonly NativeVertex[] Quad =
	[
		new() { Position = new Vector3( 0, 0, 0 ), Normal = Vector3.Up, TexCoord = new Vector2( 0, 0 ), Color = new Color32( 255, 0, 0, 255 ) },
		new() { Position = new Vector3( 10, 0, 0 ), Normal = Vector3.Up, TexCoord = new Vector2( 1, 0 ), Color = new Color32( 0, 255, 0, 255 ) },
		new() { Position = new Vector3( 10, 10, 0 ), Normal = Vector3.Up, TexCoord = new Vector2( 1, 1 ), Color = new Color32( 0, 0, 255, 255 ) },
		new() { Position = new Vector3( 0, 10, 5 ), Normal = Vector3.Up, TexCoord = new Vector2( 0, 1 ), Color = new Color32( 9, 9, 9, 255 ) },
	];

	/// <summary>
	/// A native mesh object's data is copied out field by field through its layout's offsets, with its indices and bounds; an
	/// index past the vertices reads as 0, and a trailing partial primitive is dropped.
	/// </summary>
	[TestMethod]
	public void ToolMeshReadsVerticesThroughTheirLayout()
	{
		var entry = ReadMesh( Quad, [0, 1, 2, 2, 3, 0, 1, 9], 3 );
		Assert.IsNotNull( entry );
		Assert.AreEqual( 4, entry.Vertices.Length );
		Assert.AreEqual( new Vector3( 10, 10, 0 ), entry.Vertices[2].Position );
		Assert.AreEqual( new Vector4( 1, 1, 0, 0 ), entry.Vertices[2].TexCoord0 );
		Assert.AreEqual( new Color32( 0, 0, 255, 255 ), entry.Vertices[2].Color );
		Assert.AreEqual( new Vector4( 1, 0, 0, 1 ), entry.Vertices[2].Tangent );
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 2, 3, 0 }, entry.Indices );
		Assert.AreEqual( new Vector3( 0, 0, 0 ), entry.Bounds.Mins );
		Assert.AreEqual( new Vector3( 10, 10, 5 ), entry.Bounds.Maxs );

		var lines = ReadMesh( Quad, [0, 1, 1, 9], 2, withNormal: false );
		CollectionAssert.AreEqual( new[] { 0, 1, 1, 0 }, lines.Indices );
		Assert.AreEqual( Vector3.Up, lines.Vertices[0].Normal );

		// No indices: the vertices in order, whole primitives
		var inOrder = ReadMesh( Quad, null, 3 );
		CollectionAssert.AreEqual( new[] { 0, 1, 2 }, inOrder.Indices );

		// Nothing to draw
		Assert.IsNull( ReadMesh( Quad, [0, 1], 3 ) );
	}

	/// <summary>
	/// Mesh objects drawn as tool geometry: a vertex per index in world space, in their override colour, each primitive's
	/// first vertex as its texture coordinate; the tool layer is found from the layer match id.
	/// </summary>
	[TestMethod]
	public void ToolMeshGeometryIsWorldSpacePrimitives()
	{
		var entry = ReadMesh( Quad, [0, 1, 1, 2], 2 );
		var vertices = new ToolSceneViews.ToolVertex[entry.Indices.Length];
		var transform = new Transform( new Vector3( 100, 0, 0 ) );
		var color = ToolMeshes.OverrideColor( new Vector4( 1, 0, 0, 1 ), 1 );
		ToolMeshes.Geometry( entry, transform, color, vertices );

		Assert.AreEqual( new Vector3( 110, 0, 0 ), vertices[1].Position );
		Assert.AreEqual( new Vector3( 110, 10, 0 ), vertices[3].Position );
		Assert.AreEqual( vertices[2].Position, vertices[3].TexCoord );
		Assert.AreEqual( vertices[0].Position, vertices[1].TexCoord );
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), vertices[0].Color );
		Assert.AreEqual( Vector3.Up, vertices[0].Normal );

		// Factor 0 is white whatever the override colour
		Assert.AreEqual( new Color32( 255, 255, 255, 255 ), ToolMeshes.OverrideColor( new Vector4( 0, 0, 0, 0 ), 0 ) );

		Assert.AreEqual( -1, ToolMeshes.ToolLayerOf( 0 ) );
		Assert.AreEqual( 1, ToolMeshes.ToolLayerOf( new Sandbox.StringToken( "Tools_Opaque" ).Value ) );
		Assert.AreEqual( 14, ToolMeshes.ToolLayerOf( new Sandbox.StringToken( "Tools_ScreenSpace" ).Value ) );
		Assert.AreEqual( -1, ToolMeshes.ToolLayerOf( new Sandbox.StringToken( "StaticOverlayLayer" ).Value ) );
	}

	/// <summary>
	/// An overlay added to a world with no managed twin gets no handle (native then draws it nowhere), and removing a handle
	/// that isn't one does nothing.
	/// </summary>
	[TestMethod]
	public unsafe void HostAddsNoOverlayToAMissingWorld()
	{
		var table = ToolSceneHost.Get();
		var before = ToolSceneHost.Overlays.Count;
		Assert.AreEqual( 0, table->AddOverlay( int.MaxValue, (IntPtr)0x1234, IntPtr.Zero, IntPtr.Zero ) );
		table->RemoveOverlay( 0 );
		table->RemoveOverlay( int.MaxValue );
		Assert.AreEqual( before, ToolSceneHost.Overlays.Count );
	}

	/// <summary>
	/// Overlays are kept by world in the order they were added, each with a handle of its own; a removed one is gone from
	/// its world's list and its handle doesn't remove another.
	/// </summary>
	[TestMethod]
	public void OverlaysAreKeptByWorldInOrder()
	{
		var registry = new OverlayRegistry();
		var worldA = new object();
		var worldB = new object();

		var a1 = registry.Add( worldA, 1, 0, 0 );
		var b1 = registry.Add( worldB, 2, 0, 0 );
		var a2 = registry.Add( worldA, 3, 0, 0 );
		var a3 = registry.Add( worldA, 4, 0, 0 );
		Assert.AreEqual( 4, new[] { a1, b1, a2, a3 }.Distinct().Count() );
		Assert.IsFalse( new[] { a1, b1, a2, a3 }.Contains( 0 ) );
		Assert.AreEqual( 4, registry.Count );

		CollectionAssert.AreEqual( new IntPtr[] { 1, 3, 4 }, registry.In( worldA ).Select( x => x.Native ).ToArray() );
		CollectionAssert.AreEqual( new IntPtr[] { 2 }, registry.In( worldB ).Select( x => x.Native ).ToArray() );

		Assert.IsTrue( registry.Remove( a2 ) );
		Assert.IsFalse( registry.Remove( a2 ) );
		Assert.IsFalse( registry.Remove( 0 ) );
		CollectionAssert.AreEqual( new IntPtr[] { 1, 4 }, registry.In( worldA ).Select( x => x.Native ).ToArray() );
		Assert.AreEqual( 3, registry.Count );

		// A world's last overlay gone: it has none, and a new one starts its list again
		Assert.IsTrue( registry.Remove( b1 ) );
		Assert.AreEqual( 0, registry.In( worldB ).Count );
		registry.Add( worldB, 5, 0, 0 );
		CollectionAssert.AreEqual( new IntPtr[] { 5 }, registry.In( worldB ).Select( x => x.Native ).ToArray() );

		Assert.AreEqual( 0, registry.In( new object() ).Count );
		Assert.AreEqual( 0, registry.In( null ).Count );
	}

	/// <summary>
	/// Removing many overlays at once (a tool rebuilding its vertex lists) leaves the rest in order.
	/// </summary>
	[TestMethod]
	public void ManyOverlaysRemovedKeepTheRestInOrder()
	{
		var registry = new OverlayRegistry();
		var world = new object();
		var handles = Enumerable.Range( 1, 1000 ).Select( i => registry.Add( world, i, 0, 0 ) ).ToArray();
		for ( int i = 0; i < handles.Length; i += 2 )
			Assert.IsTrue( registry.Remove( handles[i] ) );

		CollectionAssert.AreEqual( Enumerable.Range( 1, 1000 ).Where( i => i % 2 == 0 ).Select( i => (IntPtr)i ).ToArray(),
			registry.In( world ).Select( x => x.Native ).ToArray() );
		Assert.AreEqual( 500, registry.Count );
	}

	/// <summary>
	/// A native tool's texture read (<c>ToolTexturePixels_t</c>, src/public/toolutils2/toolrenderutils.h) is laid out as native
	/// lays it out (x64).
	/// </summary>
	[TestMethod]
	public void TexturePixelsRequestMatchesNativeLayout()
	{
		Assert.AreEqual( 32, Marshal.SizeOf<ToolTexturePixels.Request>() );
		Assert.AreEqual( 8, (int)Marshal.OffsetOf<ToolTexturePixels.Request>( nameof( ToolTexturePixels.Request.Width ) ) );
		Assert.AreEqual( 16, (int)Marshal.OffsetOf<ToolTexturePixels.Request>( nameof( ToolTexturePixels.Request.Pixels ) ) );
		Assert.AreEqual( 24, (int)Marshal.OffsetOf<ToolTexturePixels.Request>( nameof( ToolTexturePixels.Request.Handled ) ) );
	}

	/// <summary>
	/// A texture preview showing one channel shows it as opaque grey, as native's overlay blit does.
	/// </summary>
	[TestMethod]
	public void ScreenLayerChannelIsGrey()
	{
		Color32[] pixels = [new Color32( 10, 20, 30, 40 ), new Color32( 50, 60, 70, 80 )];
		ToolSceneViews.ToolScreenLayer.Grey( pixels, ToolSceneViews.ToolScreenLayer.Channel.Green );
		CollectionAssert.AreEqual( new[] { new Color32( 20, 20, 20, 255 ), new Color32( 60, 60, 60, 255 ) }, pixels );

		pixels = [new Color32( 10, 20, 30, 40 )];
		ToolSceneViews.ToolScreenLayer.Grey( pixels, ToolSceneViews.ToolScreenLayer.Channel.Alpha );
		CollectionAssert.AreEqual( new[] { new Color32( 40, 40, 40, 255 ) }, pixels );
	}

	/// <summary>
	/// The raytraced preview's image (RGB floats) is uploaded as RGBA floats with alpha 1.
	/// </summary>
	[TestMethod]
	public void RaytracedImageExpandsToRgba()
	{
		float[] rgb = [0.1f, 0.2f, 0.3f, 4, 5, 6];
		var rgba = new float[8];
		ToolSceneViews.ToolRaytraced.Expand( rgb, rgba );
		CollectionAssert.AreEqual( new float[] { 0.1f, 0.2f, 0.3f, 1, 4, 5, 6, 1 }, rgba );
	}

	/// <summary>
	/// Read-backs come back as RGBA8 and are written in the format native asked for.
	/// </summary>
	[TestMethod]
	public void PixelsConvertToTheAskedFormat()
	{
		byte[] rgba = [10, 20, 30, 40, 50, 60, 70, 80];

		var rgb = new byte[6];
		ToolSceneViews.Convert( rgba, rgb, ToolSceneViews.PixelFormat.Rgb888 );
		CollectionAssert.AreEqual( new byte[] { 10, 20, 30, 50, 60, 70 }, rgb );

		var bgra = new byte[8];
		ToolSceneViews.Convert( rgba, bgra, ToolSceneViews.PixelFormat.Bgra8888 );
		CollectionAssert.AreEqual( new byte[] { 30, 20, 10, 40, 70, 60, 50, 80 }, bgra );

		var same = new byte[8];
		ToolSceneViews.Convert( rgba, same, ToolSceneViews.PixelFormat.Rgba8888 );
		CollectionAssert.AreEqual( rgba, same );
	}

	/// <summary>
	/// Hammer's selection draws in native's colours: its overlay rectangle's vertex colour and the outline's colour are sRGB,
	/// made linear as <c>tools_selection_overlay</c> and <c>SRGBColorToLinearColor</c> make them, with the alpha kept.
	/// </summary>
	[TestMethod]
	public void SelectionColoursAreNativesMadeLinear()
	{
		var tint = ToolSceneViews.ToolSelection.TintFor( new Color32( 255, 183, 45, 96 ) );
		Assert.AreEqual( 1.0f, tint.x, 1e-4f );
		Assert.AreEqual( 0.4735f, tint.y, 1e-3f );
		Assert.AreEqual( 0.0262f, tint.z, 1e-3f );
		Assert.AreEqual( 96 / 255.0f, tint.w, 1e-4f );

		var outline = ToolSceneViews.ToolSelection.SelectedOutlineColor;
		Assert.AreEqual( 0.4735f, outline.y, 1e-3f );
		Assert.AreEqual( 1.0f, outline.w );
	}
}
