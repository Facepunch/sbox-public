using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Models;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// What a map loads goes when it's unloaded: a material's texture borrowed outside the worlds doesn't keep the material
/// (a map's sky, first read by a water body's reflection before the map's world held it, stayed: 64 MiB a cube), and a
/// model made at run time goes once no world holds it (a game's procedural model held a vertex page and a 56 MiB index page).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ContentLifetimeTests : RenderGpuTest
{
	[TestMethod]
	public void ABorrowedMaterialGoesWithTheWorldThatHeldIt()
	{
		const string sky = "materials/skybox/skybox_day_01.vmat";
		using var backend = new BackendDevice( Device );
		if ( backend.LoadedMaterialTexture( sky, "g_tSkyTexture" ) is null ) Missing.Content( "No compiled sky material" );
		var materials = backend.MaterialsFreed;
		var textures = backend.TexturesFreed;

		// A world holds it, then goes
		backend.ModelMaterial( sky );
		backend.ReleaseModelMaterial( sky );
		Assert.AreEqual( materials + 1, backend.MaterialsFreed, "the borrowed material went with the world" );
		Assert.IsTrue( backend.TexturesFreed > textures, "and its sky texture with it" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A map's last world going lets go of the textures read by path from the map's folder, but not one another holder still
	/// holds (a model's material, <see cref="BackendDevice.HoldTexture"/>): that one keeps its image and goes with its last
	/// holder. Before, the map's unload disposed it under the holder.
	/// </summary>
	[TestMethod]
	public void AMapsTextureAnotherOwnerHoldsOutlivesTheMap()
	{
		const string map = "maps/test";
		const string shared = "maps/test/materials/shared.vtex";
		const string own = "maps/test/lightprobes/volume.vtex";
		var game = ContentFiles.FindGame();
		var source = game.Find( "textures/dev/blue_noise_256.vtex" );
		if ( source is null ) Missing.Content( "No compiled blue noise texture" );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-maptextures-{Guid.NewGuid():N}" );
		foreach ( var path in (string[])[shared, own] )
		{
			var file = Path.Combine( folder, path + "_c" );
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.Copy( source, file );
		}

		Directory.CreateDirectory( Path.Combine( folder, "empty" ) );
		try
		{
			var content = new ContentFiles( Path.Combine( folder, "empty" ) ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, name ) : null };
			using var backend = new BackendDevice( Device, content );
			backend.ReadMapWorldForTests( map, new Borealis.Source2.World.WorldFile { Nodes = [], EntityLumps = [], Lightmaps = [] } );

			// A world draws the map; its lightmaps and probe volume are read by path, and the shared texture is both the map's
			// and held by another owner
			backend.HoldMapLightmaps( map );
			backend.MapLightmapParameters( map );
			var mapOwn = (BackendTexture)backend.LoadTexture( own );
			var texture = (BackendTexture)backend.LoadTexture( shared );
			Assert.AreSame( texture, backend.HoldTexture( shared ) );
			Device.WaitIdle();
			var pixels = ReadPixels( texture.Handle );

			// The map's last world goes
			backend.ReleaseMapLightmaps( map );
			Assert.AreEqual( 1, backend.MapLightmapsReleased );
			Assert.IsFalse( mapOwn.IsValid, "the map's own texture went with it" );
			Assert.IsTrue( texture.IsValid && Device.IsAlive( texture.Handle ), "the held texture stays for its holder" );
			Assert.AreSame( texture, backend.HeldTexture( shared ), "and is still the one its path finds" );
			Assert.AreEqual( (1, false), backend.TextureLife( shared ), "held, no longer pinned by the map" );
			CollectionAssert.AreEqual( pixels, ReadPixels( texture.Handle ), "with its pixels" );

			// Its last holder lets go: it goes
			var freed = backend.TexturesFreed;
			backend.ReleaseTexture( shared );
			Assert.AreEqual( freed + 1, backend.TexturesFreed );
			Assert.IsFalse( texture.IsValid, "gone with its last holder" );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	// A sampled texture's mip 0, left in the layout it was read in
	byte[] ReadPixels( TextureHandle texture )
	{
		var pixels = ReadBack( texture, ImageLayout.ShaderRead );
		var list = Device.BeginCommandList( QueueType.Graphics, "Back to shader read" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopySource, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		Device.Wait( Device.Submit( list ) );
		return pixels;
	}

	/// <summary>
	/// A texture loaded for good (<see cref="BackendDevice.LoadTexture"/>: the view's lookup tables) is what the engine's own
	/// load of the file borrows (<see cref="BackendDevice.PinnedTexture"/>), rather than a second copy; one only held (a
	/// model's material's) isn't, as it goes when its holders do.
	/// </summary>
	[TestMethod]
	public void APinnedTextureIsSharedAndAHeldOneIsnt()
	{
		const string blueNoise = "textures/dev/blue_noise_256.vtex";
		const string brdf = "textures/dev/ggx_integrate_brdf_lut_schlick.vtex";
		using var backend = new BackendDevice( Device );
		if ( backend.Content.TryRead( blueNoise ) is null || backend.Content.TryRead( brdf ) is null ) Missing.Content( "No compiled lookup tables" );

		Assert.IsNull( backend.PinnedTexture( blueNoise ), "not loaded yet" );
		var loaded = backend.LoadTexture( blueNoise );
		Assert.AreSame( loaded, backend.PinnedTexture( blueNoise ) );

		backend.HoldTexture( brdf );
		Assert.IsNull( backend.PinnedTexture( brdf ), "held, not pinned" );
		backend.ReleaseTexture( brdf );
		Device.WaitIdle();
	}

	/// <summary>
	/// A texture a material drawn as a surface names but its surface doesn't read (a water material's caustics, which only
	/// the CPU reads: a WaterBody projects them with a LightModulator) is still the material's texture, borrowed with it
	/// and gone with it. It used to be unreadable, and the caustics drew transparent.
	/// </summary>
	[TestMethod]
	public void ASurfaceMaterialsUnreadTextureIsBorrowedWithIt()
	{
		const string water = "materials/water/dark.water.vmat";
		using var backend = new BackendDevice( Device );
		if ( backend.Content.TryRead( water ) is null ) Missing.Content( "No compiled water material" );
		var caustics = backend.LoadedMaterialTexture( water, "g_tCaustics" );
		Assert.IsNotNull( caustics, "the caustics texture" );
		Assert.IsTrue( caustics is BackendTexture { } loaded && Device.InfoOf( loaded.Handle ).Width > 1, "the file's texture, not a placeholder" );
		if ( backend.HeldMaterial( water ) is not ConvertedMaterial ) Assert.Inconclusive( "Water isn't drawn as a surface here" );
		var textures = backend.TexturesFreed;

		// A world holds it, then goes
		backend.ModelMaterial( water );
		backend.ReleaseModelMaterial( water );
		backend.ReleaseModelMaterial( water );
		Assert.IsTrue( backend.TexturesFreed > textures, "the caustics went with the material" );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ARunTimeModelNoWorldHoldsIsFreed()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( "models/dev/box.vmdl" ) is not { } data ) { Missing.Content( "models/dev/box.vmdl isn't built" ); return; }
		var mesh = BackendModel.Create( backend, ModelFile.Read( data, backend.Content.TryRead ) );
		var pages = backend.GpuDrivenTables.Bytes.Pages;
		Assert.IsTrue( pages > 0, "it's in the pages" );

		var grace = BackendDevice.ModelGraceSeconds;
		BackendDevice.ModelGraceSeconds = 0;
		try
		{
			// A world draws it, then goes: it's freed at the next frame's start, its pages with it
			backend.TrackModel( mesh );
			backend.HoldModel( mesh );
			backend.BeginFrame();
			Assert.IsFalse( ((BackendModel)mesh.Geometry).Freed, "held, it stays" );
			backend.ReleaseModel( mesh );
			backend.BeginFrame();
			Assert.IsTrue( ((BackendModel)mesh.Geometry).Freed, "let go, it's freed" );
			Assert.AreEqual( 1, backend.ModelsFreed );
			Assert.AreEqual( 0L, backend.GpuDrivenTables.Bytes.Pages, "and its pages, the ones being filled too" );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
		}

		Device.WaitIdle();
	}

	/// <summary>
	/// A freed material's GPU-driven records are forgotten at the next frame's start: their keys held the material (and its
	/// textures) for good, a map's worth each load.
	/// </summary>
	[TestMethod]
	public void AFreedMaterialsRecordsAreForgotten()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var path = new[] { "materials/default.vmat", "materials/dev/dev_measuregeneric01.vmat", "materials/dev/reflectivity_30.vmat" }.FirstOrDefault( p => backend.Content.TryRead( p ) is not null );
		if ( path is null ) { Missing.Content( "No compiled dev material" ); return; }

		var material = backend.ModelMaterial( path );
		Assert.IsNotNull( material, path );
		var key = new GpuDrivenTables.MaterialRecordKey( material, 0, null, false, 0 );
		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );
		Assert.IsTrue( backend.GpuDrivenTables.TryMaterial( key, out _ ), "the record is made" );

		backend.BeginFrame();
		Assert.IsTrue( backend.GpuDrivenTables.TryMaterial( key, out _ ), "kept while the material is held" );

		backend.ReleaseModelMaterial( path );
		backend.BeginFrame();
		Assert.IsFalse( backend.GpuDrivenTables.TryMaterial( key, out _ ), "forgotten once the material is freed" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material made for one owner (a game's material changed in code) whose owner is gone (<see cref="BackendDevice.ReleaseMaterial"/>,
	/// from the engine material's finalizer) is freed at the next frame's start as a released shared one is: its GPU-driven
	/// records go, and its material objects, which held it and its textures (a reloaded mount's images) for good.
	/// </summary>
	[TestMethod]
	public void AReleasedOwnMaterialsRecordsAreForgotten()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var path = new[] { "materials/default.vmat", "materials/dev/dev_measuregeneric01.vmat", "materials/dev/reflectivity_30.vmat" }.FirstOrDefault( p => backend.Content.TryRead( p ) is not null );
		if ( path is null ) { Missing.Content( "No compiled dev material" ); return; }

		var material = backend.LoadMaterial( path, null, null, $"{path} (set in code)" );
		var key = new GpuDrivenTables.MaterialRecordKey( material, 0, null, false, 0 );
		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );

		backend.BeginFrame();
		Assert.IsTrue( backend.GpuDrivenTables.TryMaterial( key, out _ ), "kept while its owner holds it" );

		backend.ReleaseMaterial( material );
		backend.BeginFrame();
		Assert.IsFalse( backend.GpuDrivenTables.TryMaterial( key, out _ ), "forgotten once its owner let go" );
		Device.WaitIdle();
	}

	sealed class CountedLease : ITextureLease
	{
		public int Ended;
		public readonly List<TextureViewHandle> Adopted = new();
		public bool Closed { get; set; }
		public void Adopt( TextureViewHandle view ) => Adopted.Add( view );
		public void Dispose() => Ended++;
	}

	/// <summary>
	/// A view of an image someone else owns (an engine texture's, with a lease on it) disposed, even twice, ends its lease
	/// and leaves the image to its owner; a texture of its own destroys its image.
	/// </summary>
	[TestMethod]
	public void DisposingALeasedTextureLeavesItsImage()
	{
		using var backend = new BackendDevice( Device );
		var desc = new TextureDesc { Width = 4, Height = 4, Mips = 1, Samples = 1, Format = TextureFormat.RGBA8888 };
		var image = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "Owned elsewhere" ) );
		using var lease = new CountedLease();
		var view = new BackendTexture( backend, image, desc, "View" ) { Lease = lease };
		view.Dispose();
		view.Dispose();
		Assert.AreEqual( 1, lease.Ended, "its lease ended once" );
		Assert.IsTrue( Device.IsAlive( image ), "the image is its owner's" );

		var own = new BackendTexture( backend, image, desc, "Own" );
		own.Dispose();
		Assert.IsFalse( Device.IsAlive( image ), "a texture of its own destroys its image" );
		Device.WaitIdle();
	}

	/// <summary>
	/// The views made over a leased texture's image for it (its array view) are its lease's: disposing the texture leaves them
	/// to the lease, which retires them with the image's lease, so a view collected undisposed leaves none behind.
	/// </summary>
	[TestMethod]
	public void ALeasedTexturesOwnViewsGoWithItsLease()
	{
		using var backend = new BackendDevice( Device );
		var desc = new TextureDesc { Width = 4, Height = 4, Mips = 1, Samples = 1, Format = TextureFormat.RGBA8888 };
		var image = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "Owned elsewhere" ) );
		var baseline = Device.Views.Count;
		using var lease = new CountedLease();
		var view = new BackendTexture( backend, image, desc, "View" ) { Lease = lease, Dimension = TextureDimension.Texture2D };
		view.ViewIndex( false, TextureViewDimension.Texture2DArray );
		Assert.AreEqual( 1, lease.Adopted.Count, "its array view is the lease's" );
		Assert.AreEqual( baseline + 1, Device.Views.Count );

		view.Dispose();
		Assert.AreEqual( 1, lease.Ended );
		Assert.AreEqual( baseline + 1, Device.Views.Count, "left to the lease, not destroyed twice" );
		foreach ( var made in lease.Adopted ) Device.Destroy( made );

		// Its owner gone (the lease closed): no longer valid, and read as the missing texture
		using var held = new BackendTexture( backend, image, desc, "Held" ) { Lease = lease };
		Assert.IsTrue( held.IsValid );
		lease.Closed = true;
		Assert.IsFalse( held.IsValid, "a view whose owner closed isn't valid" );
		Assert.AreEqual( backend.MissingTextureViewIndex( false ), held.BindlessIndex, "and binds the missing texture" );
		Assert.AreEqual( baseline, Device.Views.Count, "the lease's retirement takes the views back to the baseline" );
		Device.Destroy( image );
		Device.WaitIdle();
	}

	/// <summary>
	/// A view's hold on a material's texture (<see cref="BackendDevice.HoldMaterialTexture"/>) is on that very texture: the
	/// material let go of (a map unloaded), the held texture is kept; the material loaded again names a new texture, held
	/// on its own; the old one goes with its last hold, which doesn't touch the new one's.
	/// </summary>
	[TestMethod]
	public void AViewsHoldIsOnTheTextureNotItsPath()
	{
		const string sky = "materials/skybox/skybox_day_01.vmat";
		using var backend = new BackendDevice( Device );
		if ( backend.Content.TryRead( sky ) is null ) { Missing.Content( "No compiled sky material" ); return; }

		backend.ModelMaterial( sky );
		var first = backend.HoldMaterialTexture( sky, "g_tSkyTexture", out var held );
		Assert.IsNotNull( first );
		if ( !held ) Assert.Inconclusive( "The sky's texture isn't loaded by path here" );
		Assert.AreEqual( 1, backend.ViewHoldsOn( first ) );

		backend.ReleaseModelMaterial( sky );
		Assert.IsTrue( first.IsValid, "let go of with its material, kept for the view" );

		backend.ModelMaterial( sky );
		var second = backend.HoldMaterialTexture( sky, "g_tSkyTexture", out held );
		Assert.AreNotSame( first, second, "loaded again, a texture of its own" );
		Assert.IsTrue( held );

		backend.ReleaseViewHold( first );
		Assert.IsFalse( first.IsValid, "the old one goes with its last hold" );
		Assert.AreEqual( 1, backend.ViewHoldsOn( second ), "the new one's hold isn't charged" );
		Assert.IsTrue( second.IsValid );

		backend.ReleaseViewHold( second );
		Assert.IsTrue( second.IsValid, "still its material's" );
		backend.ReleaseModelMaterial( sky );
		Assert.IsFalse( second.IsValid, "and goes with it" );
		Device.WaitIdle();
	}

	/// <summary>The device's own textures (a material's defaults) need no hold: kept for good.</summary>
	[TestMethod]
	public void ReleasingAViewHoldNobodyTookDoesNothing()
	{
		using var backend = new BackendDevice( Device );
		backend.ReleaseViewHold( backend.ErrorTexture );
		Assert.IsTrue( backend.ErrorTexture.IsValid );
		Assert.AreEqual( 0, backend.ViewHoldsOn( backend.ErrorTexture ) );
	}

	static readonly string[] MaterialPaths = ["materials/skybox/skybox_day_01.vmat", "materials/default/white.vmat", "materials/default.vmat", "materials/dev/dev_measuregeneric01.vmat", "materials/dev/reflectivity_30.vmat"];

	/// <summary>A compiled material that loads as a plain backend material here (not a surface), or null.</summary>
	static string DevMaterial( BackendDevice backend ) => MaterialPaths.FirstOrDefault( p => backend.Content.TryRead( p ) is not null && backend.LoadMaterial( p, null, null, $"{p} (probe)" ) is BackendMaterial );

	/// <summary>
	/// A freed shared material that's a plain backend material (not a surface), known only to the GPU-driven material table,
	/// is forgotten there and retired at the next frame's start: its material objects held it and its textures for good.
	/// </summary>
	[TestMethod]
	public void AFreedPlainMaterialOnlyInTheGpuDrivenTableIsRetired()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, RetiredMaterials = new() };
		if ( DevMaterial( backend ) is not { } path ) { Missing.Content( "No compiled dev material" ); return; }

		var material = backend.ModelMaterial( path );
		if ( material is not BackendMaterial ) Assert.Inconclusive( $"{path} is a {material?.GetType().Name} here" );
		var key = new GpuDrivenTables.MaterialRecordKey( material, 0, null, false, 0 );
		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );

		backend.BeginFrame();
		backend.ReleaseModelMaterial( path );
		Assert.AreEqual( 0, backend.RetiredMaterials.Count, "freed at the next frame's start, not on release" );
		backend.BeginFrame();
		Assert.IsFalse( backend.GpuDrivenTables.TryMaterial( key, out _ ), "its record is forgotten" );
		Assert.AreEqual( 1, backend.RetiredMaterials.Count( m => ReferenceEquals( m, material ) ), "and it's retired, once" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A released own material that's a surface: the fallback the engine's draws take for it is forgotten in the GPU-driven
	/// tables and retired with it, once, and stays the surface's, so a draw kept from before still draws with it.
	/// </summary>
	[TestMethod]
	public void AReleasedSurfaceKeepsItsFallbackAndForgetsItsRecords()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, RetiredMaterials = new() };
		var path = MaterialPaths.FirstOrDefault( p => backend.Content.TryRead( p ) is not null && backend.LoadMaterial( p, null, null, $"{p} (probe)" ) is SurfaceMaterial { Fallback: not null } );
		if ( path is null ) { Missing.Content( "No compiled material drawn as a surface with a fallback" ); return; }

		var material = backend.LoadMaterial( path, null, null, $"{path} (set in code)" );
		if ( material is not SurfaceMaterial { Fallback: { } fallback } surface ) { Assert.Inconclusive( $"{path} has no surface with a fallback here" ); return; }
		var key = new GpuDrivenTables.MaterialRecordKey( fallback, 0, null, false, 0 );
		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );
		backend.BeginFrame();
		Assert.IsTrue( backend.GpuDrivenTables.TryMaterial( key, out _ ) );

		backend.ReleaseMaterial( material );
		backend.BeginFrame();
		Assert.IsFalse( backend.GpuDrivenTables.TryMaterial( key, out _ ), "the fallback's record went with the surface" );
		Assert.AreSame( fallback, surface.Fallback, "the surface keeps its fallback" );
		Assert.AreEqual( 1, backend.RetiredMaterials.Count( m => ReferenceEquals( m, fallback ) ), "retired once" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material's owner gives it back once (<see cref="OwnedMaterial"/>): released by hand twice, it's queued once; one
	/// never released is given back by its finalizer when collected.
	/// </summary>
	[TestMethod]
	public void AnOwnedMaterialIsGivenBackOnce()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, RetiredMaterials = new() };
		if ( DevMaterial( backend ) is not { } path ) { Missing.Content( "No compiled dev material" ); return; }

		backend.BeginFrame();
		var released = backend.LoadMaterial( path, null, null, $"{path} (released)" );
		var holder = new OwnedMaterial( backend, released );
		holder.Release();
		holder.Release();
		Assert.AreEqual( 1, backend.PendingMaterialReleases, "released twice, queued once" );

		var collected = Collected( backend, path, out var material );
		for ( int i = 0; i < 4 && collected.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		if ( collected.IsAlive ) Assert.Inconclusive( "The holder wasn't collected" );
		GC.KeepAlive( holder );
		Assert.AreEqual( 2, backend.PendingMaterialReleases, "the collected holder gave its material back" );
		backend.BeginFrame();
		CollectionAssert.AreEquivalent( new[] { released, material }, backend.RetiredMaterials );
		Device.WaitIdle();
	}

	// Out of line, so nothing keeps the holder alive once it returns
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference Collected( BackendDevice backend, string path, out GpuMaterial material )
	{
		material = backend.LoadMaterial( path, null, null, $"{path} (collected)" );
		return new WeakReference( new OwnedMaterial( backend, material ) );
	}

	/// <summary>
	/// A released own material a draw kept from before still draws, frame after frame: its record is made again once and
	/// reused while the draw goes on (the material table doesn't grow every frame), and goes some frames after the last draw,
	/// when nothing holds the material any more.
	/// </summary>
	[TestMethod]
	public void ARetainedDrawOfAReleasedMaterialReusesItsRecordThenLetsItGo()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( DevMaterial( backend ) is not { } path ) { Missing.Content( "No compiled dev material" ); return; }

		var weak = DrawReleasedFor( backend, path, 40, out var grown );
		Assert.AreEqual( 0, grown, "the material table didn't grow while the kept draw went on" );

		for ( int i = 0; i <= BackendDevice.LingerFrames + 1; i++ ) backend.BeginFrame();
		Assert.AreEqual( 0, backend.Lingering, "retired once undrawn" );
		Assert.IsFalse( HasRecord( backend, weak ), "its record went after the last draw" );
		for ( int i = 0; i < 4 && weak.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( weak.IsAlive, "nothing holds the released material once its draws stop" );
		Device.WaitIdle();
	}

	// A material released, then drawn by a kept draw for frames: the material table's growth after the first of them
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference DrawReleasedFor( BackendDevice backend, string path, int frames, out long grown )
	{
		var material = backend.LoadMaterial( path, null, null, $"{path} (set in code)" );
		var key = new GpuDrivenTables.MaterialRecordKey( material, 0, null, false, 0 );
		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );
		backend.ReleaseMaterial( material );
		backend.BeginFrame();
		Assert.IsFalse( backend.GpuDrivenTables.TryMaterial( key, out _ ), "forgotten at the release" );

		backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );
		backend.BeginFrame();
		var first = backend.GpuDrivenTables.Bytes.Materials;
		for ( int frame = 0; frame < frames; frame++ )
		{
			backend.GpuDrivenTables.Material( key, 16, 0, static ( _, bytes ) => bytes.Clear() );
			backend.BeginFrame();
			Assert.IsTrue( backend.GpuDrivenTables.TryMaterial( key, out _ ), "kept while drawn" );
		}

		Assert.AreEqual( 1, backend.Lingering );
		grown = backend.GpuDrivenTables.Bytes.Materials - first;
		return new WeakReference( material );
	}

	// Out of line, so the key made here doesn't keep the material alive in the caller's frame
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static bool HasRecord( BackendDevice backend, WeakReference weak ) => weak.Target is GpuMaterial material && backend.GpuDrivenTables.TryMaterial( new GpuDrivenTables.MaterialRecordKey( material, 0, null, false, 0 ), out _ );

	/// <summary>
	/// CPU-driven draws (through material objects) of a released material and of a live one, in front of a surface: at the next
	/// frame's start only the released one's objects are dropped (in one pass), the frame after still draws as before (the
	/// kept mesh makes the released one's objects again, under a key that holds it), and once its mesh is gone they're
	/// retired and the material is collected.
	/// </summary>
	[TestMethod]
	public void AReleasedMaterialsObjectsGoAndComeBackOnlyWhileDrawn()
	{
		using var backend = new BackendDevice( Device ) { GpuDriven = false, MaterialObjects = true };
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			const string depthOnly = "materials/dev/depth_only.vmat";
			if ( backend.Content.TryRead( depthOnly ) is null || backend.LoadMaterial( depthOnly, null, null, "Kept" ) is not BackendMaterial kept ) { Assert.Inconclusive( "No CPU-driven material here" ); return; }
			var weak = DrawReleasedAndKept( backend, depthOnly, kept );
			for ( int i = 0; i < 4 && weak.IsAlive; i++ )
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
			}

			Assert.IsFalse( weak.IsAlive, "the released material is collected once its mesh is gone" );
			Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, kept ) ), "the live one's objects stay" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	WeakReference DrawReleasedAndKept( BackendDevice backend, string path, GpuMaterial kept )
	{
		const int width = 320, height = 160;
		var released = backend.LoadMaterial( path, null, null, "Released" );
		var behind = backend.CreateMaterial( "Behind", new Color( 0.9f, 0.3f, 0.2f ) );
		using var system = new RenderSystem { ParallelRecording = false };
		using var target = ViewTarget.Create( new Vector2Int( width, height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Released material test" );
		RenderWorld World( bool withReleased )
		{
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = Color.White;
			world.Lighting.AmbientColor = new Color( 0.3f, 0.3f, 0.3f, 1 );
			world.Lighting.SunShadowCascades = 0;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, kept ), new Transform( new Vector3( 0, 120, 0 ) ) ) );
			if ( withReleased ) world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, released ), new Transform( new Vector3( 0, -120, 0 ) ) ) );

			// Seen where the released box's depth doesn't hide it
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, behind ), new Transform( new Vector3( 300, -120, 0 ) ) ) );
			return world;
		}

		var view = new RenderView { Name = "Released material test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, width, height ) };
		view.Position = new Vector3( -600, 0, 0 );
		view.Rotation = Rotation.LookAt( Vector3.Forward );

		byte[] Draw( RenderWorld world )
		{
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			Device.WaitIdle();
			var (texture, layout) = BackendDevice.Unwrap( target.Color );
			var pixels = ReadBack( Device, texture, layout );
			BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
			return pixels;
		}

		var both = World( true );
		backend.BeginFrame();
		Draw( both );
		backend.BeginFrame();
		var before = Draw( both );
		Assert.IsTrue( before.Any( b => b != 0 ), "the boxes drew" );
		Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, kept ) ), $"the live one draws through material objects ({string.Join( ", ", backend.MaterialCache.Materials.Select( m => m.Name ) )} there; kept is {kept.GetType().Name} {kept.Name})" );
		Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, released ) ), "the released one draws through material objects" );

		backend.ReleaseMaterial( released );
		backend.BeginFrame();
		Assert.IsFalse( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, released ) ), "the released one's objects were dropped" );
		Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, kept ) ), "the live one's weren't" );
		CollectionAssert.AreEqual( before, Draw( both ), "the frame after draws both as before" );
		Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, released ) ), "made again for the kept mesh" );

		for ( int i = 0; i < 4; i++ )
		{
			backend.BeginFrame();
			Draw( both );
		}

		Assert.IsTrue( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, released ) ), "kept while drawn" );
		var keptOnly = World( false );
		for ( int i = 0; i <= BackendDevice.LingerFrames + 1; i++ )
		{
			backend.BeginFrame();
			Draw( keptOnly );
		}

		Assert.IsFalse( backend.MaterialCache.Materials.Any( material => ReferenceEquals( material, released ) ), "retired once its mesh was gone" );
		Assert.AreEqual( 0, backend.Lingering );
		return new WeakReference( released );
	}

	/// <summary>
	/// The device disposed with released materials still waiting for a frame's start: its queue is let go, and releases
	/// after (finalizers of holders outliving it) land nowhere, without touching the disposed device.
	/// </summary>
	[TestMethod]
	public void ADisposedDeviceDropsPendingReleases()
	{
		var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, RetiredMaterials = new() };
		if ( DevMaterial( backend ) is not { } path ) { backend.Dispose(); Missing.Content( "No compiled dev material" ); return; }

		var pending = backend.LoadMaterial( path, null, null, $"{path} (pending)" );
		var after = backend.LoadMaterial( path, null, null, $"{path} (after)" );
		backend.BeginFrame();

		backend.ReleaseMaterial( pending );
		Assert.AreEqual( 1, backend.PendingMaterialReleases );
		backend.Dispose();
		Assert.AreEqual( 0, backend.PendingMaterialReleases, "the queue went with the device" );
		backend.ReleaseMaterial( after );
		new OwnedMaterial( backend, after ).Release();
		Assert.AreEqual( 0, backend.PendingMaterialReleases );
		Assert.AreEqual( 0, backend.RetiredMaterials.Count, "nothing was freed on the disposed device" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A loaded model freed after its last holder let go takes its file as read with it (its vertices and indices): the
	/// reads of a map's models stayed for good, about 270 MiB after three rounds of a large map.
	/// </summary>
	[TestMethod]
	public void AFreedModelsFileGoesWithIt()
	{
		const string box = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is null ) { Missing.Content( $"{box} isn't built" ); return; }

		RenderMesh mesh = null;
		for ( int i = 0; i < 500 && mesh is null; i++ )
		{
			backend.BeginFrame();
			mesh = backend.LoadModelAsync( box, ulong.MaxValue, out var pending, pin: false );
			if ( mesh is null && !pending ) break;
			if ( pending ) System.Threading.Thread.Sleep( 2 );
		}
		Assert.IsNotNull( mesh, "the model loads" );
		Assert.IsTrue( backend.ModelRead( box ), "its file is kept while the model is" );

		var grace = BackendDevice.ModelGraceSeconds;
		BackendDevice.ModelGraceSeconds = 0;
		try
		{
			backend.HoldModel( mesh );
			backend.ReleaseModel( mesh );
			backend.BeginFrame();
			Assert.IsTrue( ((BackendModel)mesh.Geometry).Freed, "let go, it's freed" );
			Assert.IsFalse( backend.ModelRead( box ), "and its file with it" );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
		}

		Device.WaitIdle();
	}

	/// <summary>
	/// A model read that no model is made from (a map left while its models were still being made, a trace's read) is let go
	/// after the read-ahead time, its file with it: 328 MiB of Construct's vertices and indices stayed at the menu for good. A
	/// made model's read stays while the model does.
	/// </summary>
	[TestMethod]
	public void AnUnmadeModelReadGoes()
	{
		const string box = "models/dev/box.vmdl", sphere = "models/dev/sphere.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is null || backend.Content.TryRead( sphere ) is null ) { Missing.Content( "the dev models aren't built" ); return; }

		RenderMesh mesh = null;
		for ( int i = 0; i < 500 && mesh is null; i++ )
		{
			backend.BeginFrame();
			mesh = backend.LoadModelAsync( box, ulong.MaxValue, out var pending, pin: false );
			if ( mesh is null && !pending ) break;
			if ( pending ) System.Threading.Thread.Sleep( 2 );
		}
		Assert.IsNotNull( mesh, "the model loads" );
		Assert.IsNotNull( backend.ReadModel( sphere ).GetAwaiter().GetResult(), "the other is read, not made" );

		var idle = BackendDevice.ReadAheadSeconds;
		BackendDevice.ReadAheadSeconds = 0;
		try
		{
			// Seen unmade on one pass (every 64 frames), let go on the next
			for ( int i = 0; i < 130; i++ ) backend.BeginFrame();
			Assert.IsFalse( backend.ModelRead( sphere ), "the unmade read is let go" );
			Assert.IsTrue( backend.ModelRead( box ), "the made model's read stays" );
			Assert.IsNotNull( backend.ReadModel( sphere ).GetAwaiter().GetResult(), "asked again, it's read again" );
		}
		finally
		{
			BackendDevice.ReadAheadSeconds = idle;
		}

		Device.WaitIdle();
	}

	/// <summary>A model as a world's mirror loads it, asked each frame until it's made or isn't there.</summary>
	static RenderMesh LoadStreamed( BackendDevice backend, string path, ulong groups = ulong.MaxValue, bool pin = false )
	{
		for ( int i = 0; i < 500; i++ )
		{
			backend.BeginFrame();
			var mesh = backend.LoadModelAsync( path, groups, out var pending, pin );
			if ( !pending ) return mesh;
			System.Threading.Thread.Sleep( 2 );
		}

		Assert.Fail( $"{path} still loading" );
		return null;
	}

	/// <summary>A model as an asker that knows its resource loads it (<see cref="BackendDevice.LoadModelAsyncAt"/>), each frame until made or not there.</summary>
	static RenderMesh LoadStreamedAt( BackendDevice backend, string path, object source, int revision )
	{
		for ( int i = 0; i < 500; i++ )
		{
			backend.BeginFrame();
			var mesh = backend.LoadModelAsyncAt( path, ulong.MaxValue, out var pending, false, source, revision, path );
			if ( !pending ) return mesh;
			System.Threading.Thread.Sleep( 2 );
		}

		Assert.Fail( $"{path} still loading" );
		return null;
	}

	/// <summary>
	/// A model reloaded (its resource's revision moved) and asked for by an asker that never invalidates anything itself (a
	/// direct draw) is made again from the file as it is: the first ask at the new revision forgets the old mesh, once, and
	/// another asker at that revision gets the same new one. The old one is freed once its holder lets it go.
	/// </summary>
	[TestMethod]
	public void AReloadSeenByAnyAskerMakesTheModelAgainOnce()
	{
		const string box = "models/dev/box.vmdl", sphere = "models/dev/sphere.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is not { } boxData || backend.Content.TryRead( sphere ) is not { } sphereData ) { Missing.Content( "the dev models aren't built" ); return; }
		var root = ContentFolder( backend );
		var file = Path.Combine( root, "models", "retry", "direct.vmdl_c" );
		const string path = "models/retry/direct.vmdl";
		var resource = new object();
		var grace = BackendDevice.ModelGraceSeconds;
		try
		{
			File.WriteAllBytes( file, boxData );
			var old = LoadStreamedAt( backend, path, resource, 0 );
			Assert.IsNotNull( old );
			backend.HoldModel( old );
			Assert.AreSame( old, LoadStreamedAt( backend, path, resource, 0 ), "unchanged: the same mesh" );

			// Reloaded: a sphere now at the same path
			File.WriteAllBytes( file, sphereData );
			var made = LoadStreamedAt( backend, path, resource, 1 );
			Assert.AreNotSame( old, made, "made again at the new revision" );
			Assert.AreNotEqual( old.Bounds, made.Bounds, "from the file as it is" );
			backend.HoldModel( made );
			Assert.AreSame( made, LoadStreamedAt( backend, path, resource, 1 ), "another asker at that revision: the same one, not made again" );

			BackendDevice.ModelGraceSeconds = 0;
			backend.ReleaseModel( old );
			backend.BeginFrame();
			Assert.IsTrue( ((BackendModel)old.Geometry).Freed, "the old one retires once let go" );
			Assert.IsFalse( ((BackendModel)made.Geometry).Freed );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
			Device.WaitIdle();
			Directory.Delete( root, true );
		}
	}

	/// <summary>
	/// Two askers of one missing model: one that cached its absence sees the miss it cached end when the other's read makes
	/// the model (<see cref="BackendDevice.MissOver"/>), though that read took the miss away, and asks again.
	/// </summary>
	[TestMethod]
	public void AMissEndedByAnotherAskerIsSeen()
	{
		const string box = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is not { } data ) { Missing.Content( $"{box} isn't built" ); return; }
		var root = ContentFolder( backend );
		var wait = BackendDevice.MissingModelSeconds;
		try
		{
			BackendDevice.MissingModelSeconds = 1000;
			const string path = "models/retry/shared.vmdl";
			Assert.IsNull( LoadStreamed( backend, path ), "the first asker: not there" );
			var miss = backend.MissOf( path );
			Assert.AreNotEqual( 0L, miss, "the miss it cached" );
			Assert.IsFalse( backend.MissOver( path, miss ) );

			// Mounted, and the second asker's read makes it
			File.WriteAllBytes( Path.Combine( root, "models", "retry", "shared.vmdl_c" ), data );
			var mount = Path.Combine( root, "mount" );
			Directory.CreateDirectory( mount );
			backend.Content.Add( mount );
			Assert.IsNotNull( LoadStreamed( backend, path ), "the second asker: made" );
			Assert.IsFalse( backend.MissingModelDue( path ), "no miss left to be due" );
			Assert.IsTrue( backend.MissOver( path, miss ), "the first asker still sees its miss end" );
			Assert.IsFalse( backend.MissOver( path, 0 ), "one that cached no miss sees none" );
		}
		finally
		{
			BackendDevice.MissingModelSeconds = wait;
			Device.WaitIdle();
			Directory.Delete( root, true );
		}
	}

	/// <summary>A folder of content of its own, which the test writes compiled models into.</summary>
	static string ContentFolder( BackendDevice backend )
	{
		var root = Path.Combine( Path.GetTempPath(), $"borealis-models-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( root, "models", "retry" ) );
		backend.Content.Add( root );
		return root;
	}

	/// <summary>
	/// A model whose file isn't there when first asked for is read again, without anything reloading: at once once the content
	/// changes (a folder or package added), else after a wait that doubles while it stays missing. Asked in between, nothing
	/// is read.
	/// </summary>
	[TestMethod]
	public void AMissingModelIsReadAgainOnceItIsThere()
	{
		const string box = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is not { } data ) { Missing.Content( $"{box} isn't built" ); return; }
		var root = ContentFolder( backend );
		var (wait, most) = (BackendDevice.MissingModelSeconds, BackendDevice.MissingModelMostSeconds);
		try
		{
			// Missing, it's not looked for again while its wait lasts, even once the file is there
			BackendDevice.MissingModelSeconds = 1000;
			const string first = "models/retry/first.vmdl";
			Assert.IsNull( LoadStreamed( backend, first ), "not there" );
			File.WriteAllBytes( Path.Combine( root, "models", "retry", "first.vmdl_c" ), data );
			Assert.IsNull( LoadStreamed( backend, first ), "asked again in its wait" );
			Assert.IsFalse( backend.ModelRead( first ), "nothing read in its wait" );
			Assert.IsTrue( backend.ModelMissing( first ), "known missing" );
			Assert.IsFalse( backend.MissingModelDue( first ), "and not due: what waits for it doesn't ask" );

			// The content changing ends the wait
			var other = Path.Combine( root, "other" );
			Directory.CreateDirectory( other );
			backend.Content.Add( other );
			Assert.IsTrue( backend.MissingModelDue( first ), "due once the content changed: what waits for it asks again" );
			Assert.IsNotNull( LoadStreamed( backend, first ), "read again once the content changed" );
			Assert.IsFalse( backend.ModelMissing( first ), "and not missing once made" );

			// Its wait over, a missing one is read again with no content change or reload
			BackendDevice.MissingModelSeconds = 0;
			BackendDevice.MissingModelMostSeconds = 0;
			const string second = "models/retry/second.vmdl";
			Assert.IsNull( LoadStreamed( backend, second ), "not there" );
			Assert.IsNull( LoadStreamed( backend, second ), "still not there" );
			File.WriteAllBytes( Path.Combine( root, "models", "retry", "second.vmdl_c" ), data );
			var made = LoadStreamed( backend, second );
			Assert.IsNotNull( made, "read again after its wait" );
			Assert.AreSame( made, LoadStreamed( backend, second ), "and kept once made" );
		}
		finally
		{
			(BackendDevice.MissingModelSeconds, BackendDevice.MissingModelMostSeconds) = (wait, most);
			Device.WaitIdle();
			Directory.Delete( root, true );
		}
	}

	/// <summary>
	/// Content mounted after a model's read found nothing, but before the miss was taken, isn't a change the miss has seen:
	/// the next ask reads again rather than waiting.
	/// </summary>
	[TestMethod]
	public void AMountDuringAMissingReadIsSeen()
	{
		const string box = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is not { } data ) { Missing.Content( $"{box} isn't built" ); return; }
		var root = ContentFolder( backend );
		var wait = BackendDevice.MissingModelSeconds;
		try
		{
			BackendDevice.MissingModelSeconds = 1000;
			const string path = "models/retry/late.vmdl";
			Assert.IsNull( backend.ReadModel( path ).GetAwaiter().GetResult(), "read, not there" );

			// Mounted once the read is done, then the miss taken
			File.WriteAllBytes( Path.Combine( root, "models", "retry", "late.vmdl_c" ), data );
			var mount = Path.Combine( root, "mount" );
			Directory.CreateDirectory( mount );
			backend.Content.Add( mount );
			backend.BeginFrame();
			Assert.IsNull( backend.LoadModelAsync( path, ulong.MaxValue, out var pending, pin: false ), "the miss taken" );
			Assert.IsFalse( pending );

			Assert.IsNotNull( LoadStreamed( backend, path ), "read again: the mount came after the read began" );
		}
		finally
		{
			BackendDevice.MissingModelSeconds = wait;
			Device.WaitIdle();
			Directory.Delete( root, true );
		}
	}

	/// <summary>
	/// A model whose file changed at the same path (a reload) is made again from the file as it is, every mesh group set of
	/// it; what was made before stays while something holds it, and is freed once let go.
	/// </summary>
	[TestMethod]
	public void AReloadedModelIsMadeAgainAndTheOldFreedOnceLetGo()
	{
		const string box = "models/dev/box.vmdl", sphere = "models/dev/sphere.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is not { } boxData || backend.Content.TryRead( sphere ) is not { } sphereData ) { Missing.Content( "the dev models aren't built" ); return; }
		var root = ContentFolder( backend );
		var file = Path.Combine( root, "models", "retry", "changed.vmdl_c" );
		const string path = "models/retry/changed.vmdl";
		var grace = BackendDevice.ModelGraceSeconds;
		try
		{
			File.WriteAllBytes( file, boxData );
			var whole = LoadStreamed( backend, path );
			var first = LoadStreamed( backend, path, groups: 1 );
			Assert.IsNotNull( whole );
			Assert.IsNotNull( first );
			backend.HoldModel( whole );
			backend.HoldModel( first );
			var boxBounds = whole.Bounds;

			// The file replaced at the same path, and the model reloaded
			File.WriteAllBytes( file, sphereData );
			backend.InvalidateModel( path );
			var wholeAgain = LoadStreamed( backend, path );
			var firstAgain = LoadStreamed( backend, path, groups: 1 );
			Assert.AreNotSame( whole, wholeAgain, "made again" );
			Assert.AreNotSame( first, firstAgain, "every mesh group set of it" );
			Assert.AreNotEqual( boxBounds, wholeAgain.Bounds, "from the file as it is" );
			backend.HoldModel( wholeAgain );

			// Held, the old ones stay; let go, they're freed, and what's made now stays
			BackendDevice.ModelGraceSeconds = 0;
			backend.BeginFrame();
			Assert.IsFalse( ((BackendModel)whole.Geometry).Freed, "held, the old one stays" );
			backend.ReleaseModel( whole );
			backend.ReleaseModel( first );
			backend.BeginFrame();
			Assert.IsTrue( ((BackendModel)whole.Geometry).Freed, "let go, the old one is freed" );
			Assert.IsTrue( ((BackendModel)first.Geometry).Freed, "and the old mesh group set" );
			Assert.IsFalse( ((BackendModel)wholeAgain.Geometry).Freed, "the new one stays" );
			Assert.AreSame( wholeAgain, LoadStreamed( backend, path ), "and is what's asked for" );
			Assert.IsTrue( backend.ModelRead( path ), "with its file" );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
			Device.WaitIdle();
			Directory.Delete( root, true );
		}
	}

	/// <summary>
	/// A model loaded pinned and reloaded again and again keeps no more than what it is now: each one made before is freed
	/// once nothing draws it, pinned or not.
	/// </summary>
	[TestMethod]
	public void RepeatedReloadsOfAPinnedModelKeepOnlyTheLast()
	{
		const string box = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( box ) is null ) { Missing.Content( $"{box} isn't built" ); return; }
		var grace = BackendDevice.ModelGraceSeconds;
		BackendDevice.ModelGraceSeconds = 0;
		try
		{
			var made = new List<RenderMesh>();
			for ( int i = 0; i < 4; i++ )
			{
				if ( i > 0 ) backend.InvalidateModel( box );
				var mesh = LoadStreamed( backend, box, pin: true );
				Assert.IsNotNull( mesh );
				Assert.IsFalse( made.Contains( mesh ), $"reload {i}: made again" );
				made.Add( mesh );
				backend.BeginFrame();
				for ( int j = 0; j < made.Count; j++ )
					Assert.AreEqual( j < made.Count - 1, ((BackendModel)made[j].Geometry).Freed, $"reload {i}: model {j} freed only once it's not the last" );
			}

			Assert.AreEqual( 3, backend.ModelsFreed );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
		}

		Device.WaitIdle();
	}

	/// <summary>
	/// A model's bytes with its first mesh's buffers (its <c>MBUF</c> block) empty: one vertex and one index buffer of
	/// 0 x 0 bytes, as an empty run-time mesh saves them (a voxel chunk with no faces).
	/// </summary>
	static byte[] WithEmptyBuffers( byte[] model )
	{
		var tableStart = 8 + BitConverter.ToInt32( model, 8 );
		var blocks = BitConverter.ToInt32( model, 12 );
		for ( int i = 0; i < blocks; i++ )
		{
			var entry = tableStart + i * 12;
			if ( System.Text.Encoding.ASCII.GetString( model, entry, 4 ) != "MBUF" ) continue;

			// VBIBBlockHeader_t: the vertex then index buffer arrays (offset from the field, count), then each buffer's
			// RenderMeshBufferData_t: element count and size 0, no layout fields, no data
			var empty = new byte[64];
			BitConverter.TryWriteBytes( empty.AsSpan( 0 ), 16 );
			BitConverter.TryWriteBytes( empty.AsSpan( 4 ), 1 );
			BitConverter.TryWriteBytes( empty.AsSpan( 8 ), 32 );
			BitConverter.TryWriteBytes( empty.AsSpan( 12 ), 1 );

			// Appended, and the block's entry pointed at it
			var bytes = new byte[model.Length + empty.Length];
			model.CopyTo( bytes, 0 );
			empty.CopyTo( bytes, model.Length );
			BitConverter.TryWriteBytes( bytes.AsSpan( entry + 4 ), model.Length - (entry + 4) );
			BitConverter.TryWriteBytes( bytes.AsSpan( entry + 8 ), empty.Length );
			return bytes;
		}

		throw new InvalidOperationException( "The model has no embedded mesh buffers" );
	}

	/// <summary>
	/// An empty run-time mesh (its buffers 0 x 0) reads as a mesh that draws nothing, as native has it: made, made again
	/// when it changes, and drawn, with no warning, exception or validation error.
	/// </summary>
	[TestMethod]
	public void AnEmptyRunTimeMeshDrawsNothing()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		if ( backend.Content.TryRead( "models/dev/box.vmdl" ) is not { } data ) { Missing.Content( "models/dev/box.vmdl isn't built" ); return; }
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var warnings = new List<string>();
		backend.Warn = warnings.Add;
		try
		{
			var file = ModelFile.Read( WithEmptyBuffers( data ), backend.Content.TryRead );
			var buffers = file.Meshes[0].VertexBuffers.Single();
			Assert.AreEqual( 0, buffers.Count, "an empty vertex buffer" );
			Assert.AreEqual( 0, file.Meshes[0].IndexBuffers.Single().Count, "and index buffer" );
			Assert.IsTrue( file.Meshes[0].DrawCalls.Count > 0 && file.Meshes[0].DrawCalls.All( d => d.IndexCount == 0 && d.VertexCount == 0 ), "its draws draw nothing" );

			using var drawn = new DrawnModel( Device );
			for ( int version = 0; version < 2; version++ )
			{
				// Made, drawn, and made again as a changed run-time model is
				var mesh = BackendModel.Create( backend, ModelFile.Read( WithEmptyBuffers( data ), backend.Content.TryRead ), meshGroups: ulong.MaxValue, drawFastPath: true );
				Assert.AreEqual( 0, Enumerable.Range( 0, mesh.LodCount ).Sum( lod => mesh.DrawsForLod( lod ).Length ), "no draws" );
				drawn.Render( mesh, wait: true );
				drawn.Render( mesh, wait: true );
				((BackendModel)mesh.Geometry).Free();
			}

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, warnings.Count, string.Join( "\n", warnings ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	const string Citizen = "models/citizen/citizen.vmdl";

	/// <summary>
	/// A skinned model freed while a world still draws it draws nothing from then on: its compute skinning and draws don't bind
	/// its destroyed buffers (the menu's dressed citizen skinned its clothes from freed buffers after a game load failed),
	/// and a frame still in flight with it finishes before they go.
	/// </summary>
	[TestMethod]
	public void AFreedSkinnedModelStillDrawnBindsNothingFreed()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var drawn = new DrawnModel( Device );
			var mesh = backend.LoadModel( Citizen );
			if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );

			// Drawn twice, so its skinning's binding sets are cached; the second frame still in flight when it's freed
			drawn.Render( mesh, wait: true );
			drawn.Render( mesh, wait: false );
			((BackendModel)mesh.Geometry).Free();

			for ( int i = 0; i < 3; i++ ) drawn.Render( mesh, wait: true );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A model something still draws after its last holder let it go isn't freed: it's kept, and reported, until a grace
	/// period passes with nothing drawing it.
	/// </summary>
	[TestMethod]
	public void AModelDrawnAfterItsLastHolderLetGoIsKept()
	{
		using var backend = new BackendDevice( Device );
		if ( backend.Content.TryRead( Citizen ) is not { } data ) { Missing.Content( $"{Citizen} isn't built" ); return; }
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var warnings = new List<string>();
		backend.Warn = warnings.Add;
		var grace = BackendDevice.ModelGraceSeconds;
		try
		{
			using var drawn = new DrawnModel( Device );
			var mesh = BackendModel.Create( backend, ModelFile.Read( data, backend.Content.TryRead ) );
			var model = (BackendModel)mesh.Geometry;
			backend.TrackModel( mesh );
			backend.HoldModel( mesh );
			drawn.Render( mesh, wait: true );

			// Let go, and drawn again after: due, but kept
			backend.ReleaseModel( mesh );
			drawn.Render( mesh, wait: true );
			BackendDevice.ModelGraceSeconds = 0;
			backend.BeginFrame();
			Assert.IsFalse( model.Freed, "drawn after its last holder let go, it stays" );
			Assert.AreEqual( 1, backend.ModelsDrawnUnheld );
			Assert.AreEqual( 1, warnings.Count, "and it's reported" );
			Assert.IsTrue( warnings[0].Contains( "citizen" ), warnings[0] );

			// Not drawn since: freed
			backend.BeginFrame();
			Assert.IsTrue( model.Freed, "nothing draws it, it's freed" );
			Assert.AreEqual( 1, backend.ModelsFreed );

			// Still drawn after that: nothing
			drawn.Render( mesh, wait: true );
		}
		finally
		{
			BackendDevice.ModelGraceSeconds = grace;
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A material let go of while a model still draws with it (its textures destroyed with it) binds defaults for them from
	/// then on, not the destroyed images its kept binding sets named.
	/// </summary>
	[TestMethod]
	public void AReleasedMaterialStillDrawnBindsNoDestroyedTexture()
	{
		using var backend = new BackendDevice( Device );
		if ( backend.Content.TryRead( Citizen ) is not { } data ) { Missing.Content( $"{Citizen} isn't built" ); return; }
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var drawn = new DrawnModel( Device );
			var file = ModelFile.Read( data, backend.Content.TryRead );
			var mesh = BackendModel.Create( backend, file );
			drawn.Render( mesh, wait: true );
			drawn.Render( mesh, wait: true );

			// Every hold its draws took (BackendModel.Create holds a material per draw), let go: its textures go
			var textures = backend.TexturesFreed;
			for ( int lod = 0; lod < file.LodCount; lod++ )
			{
				for ( int m = 0; m < file.Meshes.Count; m++ )
				{
					if ( !file.DrawsAtLod( m, lod ) || (file.Meshes[m].MeshGroupMask & file.DefaultMeshGroupMask) == 0 ) continue;
					foreach ( var call in file.Meshes[m].DrawCalls ) backend.ReleaseModelMaterial( file.MaterialFor( call.Material, 0 ) );
				}
			}

			Assert.IsTrue( backend.TexturesFreed > textures, "its textures were destroyed" );
			for ( int i = 0; i < 2; i++ ) drawn.Render( mesh, wait: true );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A buffer an object's attributes name stops binding once it's destroyed: disposed, or for a borrowed one (an engine
	/// buffer), destroyed by its owner.
	/// </summary>
	[TestMethod]
	public void ADestroyedAttributeBufferIsNotLive()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var owned = new Borealis.GpuBuffer( 16, 16, Borealis.GpuBuffer.UsageFlags.Structured, "Owned" );
		RenderHost.Current = previousHost;
		var handle = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Engine buffer" } );
		var borrowed = backend.BorrowBuffer( handle, 16, 16, "Borrowed" );
		var (ownedBacking, borrowedBacking) = ((BackendBuffer)owned.Resource, (BackendBuffer)borrowed.Resource);
		Assert.IsTrue( ownedBacking.Live && borrowedBacking.Live );

		owned.Dispose();
		Device.Destroy( handle );
		Assert.IsFalse( ownedBacking.Live, "disposed" );
		Assert.IsFalse( borrowedBacking.Live, "destroyed by its owner" );
		Device.WaitIdle();
	}

	/// <summary>A model drawn posed in a world of its own, one frame a call.</summary>
	sealed class DrawnModel( Borealis.Vulkan.Device device ) : IDisposable
	{
		readonly RenderSystem system = new() { ParallelRecording = false };
		readonly ViewTarget target = ViewTarget.Create( new Vector2Int( 128, 128 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Freed model" );

		public void Render( RenderMesh mesh, bool wait )
		{
			var world = new RenderWorld();
			var obj = new MeshObject( mesh, Transform.Zero );
			obj.SetBones( mesh.BindPose.Select( Bone ).ToArray() );
			obj.LocalBounds = new BBox( mesh.Bounds.Mins - 40, mesh.Bounds.Maxs + 40 );
			world.Add( obj );

			var view = new RenderView { Name = "Freed model", FieldOfView = 60, Viewport = new Rect( 0, 0, 128, 128 ) };
			var size = mesh.Bounds.Size.Length;
			view.Rotation = Rotation.From( 20, 160, 0 );
			view.Position = mesh.Bounds.Center - view.Rotation.Forward * size * 1.4f;
			view.ZNear = size * 0.05f;
			view.ZFar = size * 10;

			device.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			if ( wait ) device.WaitIdle();
		}

		static Transform Bone( Matrix3x4 m )
		{
			var matrix = new System.Numerics.Matrix4x4( m.Row0.x, m.Row1.x, m.Row2.x, 0, m.Row0.y, m.Row1.y, m.Row2.y, 0, m.Row0.z, m.Row1.z, m.Row2.z, 0, m.Row0.w, m.Row1.w, m.Row2.w, 1 );
			System.Numerics.Matrix4x4.Decompose( matrix, out _, out var rotation, out var position );
			return new Transform( new Vector3( position.X, position.Y, position.Z ), new Rotation( rotation.X, rotation.Y, rotation.Z, rotation.W ) );
		}

		public void Dispose()
		{
			device.WaitIdle();
			target.Dispose();
			system.Dispose();
		}
	}
}
