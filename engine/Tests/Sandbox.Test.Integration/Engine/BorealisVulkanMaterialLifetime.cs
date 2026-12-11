using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Borealis.Backend;
using Sandbox.Rendering.Bridge;

namespace EngineTests;

/// <summary>
/// The materials a Borealis.Vulkan device makes for one engine material (made or changed in code) go with it: once it's
/// collected, or when a shader set on it makes them again. Shared ones (a file's, its <c>.shader</c>'s) stay.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisVulkanMaterialLifetimeTest
{
	sealed class DeviceHost( Borealis.GpuDevice device ) : Borealis.RenderHost
	{
		public override Borealis.GpuDevice Device => device;
	}

	/// <summary>A material the device made for the drawer (a backend material, whose retirement the tests watch for).</summary>
	static void Watch( Borealis.GpuMaterial material, List<Borealis.GpuMaterial> retired )
	{
		if ( material is not BackendMaterial ) Assert.Inconclusive( $"{material?.GetType().Name ?? "null"} isn't a backend material" );
	}

	static void Collect( WeakReference weak )
	{
		for ( int i = 0; i < 8 && weak.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		if ( weak.IsAlive ) Assert.Inconclusive( "The engine material wasn't collected" );

		// Their holders, collected with it, finalized
		GC.Collect();
		GC.WaitForPendingFinalizers();
	}

	/// <summary>
	/// A material made in code from a shader, collected: the scene's copy of it (MirrorContent's) and the engine drawer's are
	/// freed at the next frame's start.
	/// </summary>
	[TestMethod]
	public void MaterialsMadeForACollectedMaterialAreFreed()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var disposed = borealis.Services.RetiredMaterials = new();
			var (weak, mirror, file) = MakeAndDrop( borealis, disposed );
			Collect( weak );

			borealis.NextFrame();
			Assert.IsTrue( disposed.Contains( mirror ), "the scene's copy went with it" );
			Assert.IsTrue( disposed.Contains( file ), "the drawer's went with it" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	// Out of line, so nothing in the test keeps the material alive once it returns
	[MethodImpl( MethodImplOptions.NoInlining )]
	static (WeakReference, Borealis.GpuMaterial, Borealis.GpuMaterial) MakeAndDrop( BorealisVulkanRenderBackend borealis, List<Borealis.GpuMaterial> disposed )
	{
		var material = Material.Create( "borealis_collected", "shaders/sky.shader" );
		var mirror = MirrorContent.Material( material );
		var file = borealis.MaterialFile( material );
		Watch( mirror, disposed );
		Watch( file, disposed );
		Assert.AreNotSame( mirror, file );

		borealis.NextFrame();
		Assert.AreEqual( 0, disposed.Count, "kept while the material is alive" );
		return (new WeakReference( material ), mirror, file);
	}

	/// <summary>
	/// A shader set on a material again and again makes its copies again each time: each one made before is freed at the
	/// next frame's start, not only the last once the material is collected.
	/// </summary>
	[TestMethod]
	public void ASetShaderFreesTheMaterialsMadeBefore()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var disposed = borealis.Services.RetiredMaterials = new();
			var material = Material.Create( "borealis_reshaded", "shaders/sky.shader" );
			var shader = Shader.Load( "shaders/sky.shader" );
			var made = new List<Borealis.GpuMaterial>();
			for ( int round = 0; round < 4; round++ )
			{
				if ( round > 0 ) material.Shader = shader;
				var mirror = MirrorContent.Material( material );
				var file = borealis.MaterialFile( material );
				Assert.IsFalse( made.Contains( mirror ) || made.Contains( file ), "made again on the shader set" );
				Watch( mirror, disposed );
				Watch( file, disposed );
				made.Add( mirror );
				made.Add( file );
			}

			borealis.NextFrame();
			for ( int i = 0; i < made.Count - 2; i++ ) Assert.IsTrue( disposed.Contains( made[i] ), $"material {i}, made at an earlier shader, was freed" );
			Assert.IsFalse( disposed.Contains( made[^2] ) || disposed.Contains( made[^1] ), "the ones made last are kept" );
			Assert.AreSame( made[^2], MirrorContent.Material( material ) );
			Assert.AreSame( made[^1], borealis.MaterialFile( material ) );
			GC.KeepAlive( material );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Two engine materials draw a file's shared material (a material and its unchanged copy): the copy collected, the
	/// shared material stays for the other, as the scene's and the drawer's.
	/// </summary>
	[TestMethod]
	public void ASharedMaterialOutlivesOneOfItsDrawers()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var original = Material.Load( "materials/default.vmat" );
			if ( original is null || original.ChangedInCode || string.IsNullOrEmpty( original.FilePath ) ) Assert.Inconclusive( "No compiled default material" );

			var disposed = borealis.Services.RetiredMaterials = new();
			var mirror = MirrorContent.Material( original );
			var file = borealis.MaterialFile( original );
			if ( file is null ) Assert.Inconclusive( "The default material has no .shader material" );
			Watch( file, disposed );
			if ( mirror is BackendMaterial ) Watch( mirror, disposed );

			var weak = DrawCopy( borealis, original, mirror, file );
			Collect( weak );

			borealis.NextFrame();
			Assert.AreEqual( 0, disposed.Count, "the shared materials stay" );
			Assert.AreSame( file, borealis.MaterialFile( original ) );
			Assert.AreSame( mirror, MirrorContent.Material( original ) );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference DrawCopy( BorealisVulkanRenderBackend borealis, Material original, Borealis.GpuMaterial mirror, Borealis.GpuMaterial file )
	{
		var copy = original.CreateCopy();
		Assert.IsFalse( copy.ChangedInCode );
		Assert.AreSame( mirror, MirrorContent.Material( copy ), "the copy's scene material is the file's" );
		Assert.AreSame( file, borealis.MaterialFile( copy ), "and its drawer's the .shader's" );
		return new WeakReference( copy );
	}

	/// <summary>
	/// A value a native tool sets on a file's loaded material in place (the material editor's edits, which compile nothing) is
	/// taken by the device's copy of it when it follows native, and so is the value set back; a value native didn't change
	/// isn't written.
	/// </summary>
	[TestMethod]
	public void AFilesMaterialTakesTheValuesNativeSetsOnIt()
	{
		TestGraphics.Require();
		const string path = "materials/dev/reflectivity_10.vmat";
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		var material = Material.Load( path );
		var before = material.native.GetVector4( "g_flMetalness" );
		try
		{
			var held = borealis.Services.LoadMaterial( path );
			float? Metalness() => held switch { ConvertedMaterial c => c.FloatValue( "g_flMetalness" ), BackendMaterial b => b.Value( "g_flMetalness" )?[0], _ => null };
			Assert.IsNotNull( Metalness(), $"{held?.GetType().Name} has the value" );

			MirrorContent.FollowNativeValues( material );
			Assert.AreEqual( before.x, Metalness(), "unchanged" );

			material.native.Set( "g_flMetalness", new Vector4( 0.75f ) );
			MirrorContent.FollowNativeValues( material );
			Assert.AreEqual( 0.75f, Metalness(), "native's edit" );

			material.native.Set( "g_flMetalness", before );
			MirrorContent.FollowNativeValues( material );
			Assert.AreEqual( before.x, Metalness(), "set back" );
		}
		finally
		{
			material.native.Set( "g_flMetalness", before );
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
