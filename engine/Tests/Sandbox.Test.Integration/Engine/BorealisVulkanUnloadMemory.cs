using System.Collections.Generic;
using System.Reflection;

namespace EngineTests;

/// <summary>
/// A map loaded, drawn and unloaded again and again leaves Borealis.Vulkan's memory where the first time left it: what a load
/// made (its textures, uploads, upload pages, per-view resources) goes back once it's unloaded and the device has been idle a
/// while, rather than each load keeping a little more for good. Each upload page size kept one more spare after every load
/// (Construct, five loads: 26 MiB of spares held at the menu).
/// </summary>
[TestClass, DoNotParallelize]
public class BorealisVulkanUnloadMemory
{
	const int Size = 128;
	const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	[TestMethod]
	public void LoadingAMapAgainLeavesNoMoreMemory()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var borealis = RenderBackend.Default as BorealisVulkanRenderBackend;
		Assert.IsNotNull( borealis, "draws on Borealis.Vulkan" );

		// Spares go by frames alone here, not the game's seconds as well, so the idle frames below are enough
		var allocator = typeof( Borealis.Vulkan.Device ).GetField( "Allocator", Any ).GetValue( borealis.Device );
		var spareSeconds = allocator.GetType().GetProperty( "SpareSeconds", Any );
		var listSeconds = typeof( Borealis.Vulkan.Device ).GetProperty( "CommandListSpareSeconds", Any );
		var (oldSpare, oldLists) = ((double)spareSeconds.GetValue( allocator ), (double)listSeconds.GetValue( borealis.Device ));
		spareSeconds.SetValue( allocator, 0.0 );
		listSeconds.SetValue( borealis.Device, 0.0 );
		try
		{
			var after = new List<(long Reserved, long Used)>();
			for ( int cycle = 0; cycle < 4; cycle++ )
			{
				LoadDrawAndUnload( borealis, cycle );
				SceneWorld.FlushQueuedDeletes();
				NativeResourceCache.ClearCache();
				Idle( borealis );
				after.Add( Memory( borealis.Device ) );
			}

			var text = string.Join( "; ", after.Select( ( m, i ) => $"after load {i + 1}: {m.Reserved >> 20} MiB reserved, {m.Used >> 20} used, {(m.Reserved - m.Used) >> 20} stranded" ) );
			var first = after[0];
			var last = after[^1];
			Assert.IsTrue( last.Reserved - first.Reserved <= 8 << 20, $"reserved grew {(last.Reserved - first.Reserved) >> 20} MiB over three more loads ({text})" );
			Assert.IsTrue( last.Used - first.Used <= 4 << 20, $"used grew {(last.Used - first.Used) >> 20} MiB over three more loads ({text})" );
			Assert.IsTrue( (last.Reserved - last.Used) - (first.Reserved - first.Used) <= 8 << 20, $"stranded grew over three more loads ({text})" );
		}
		finally
		{
			spareSeconds.SetValue( allocator, oldSpare );
			listSeconds.SetValue( borealis.Device, oldLists );
		}
	}

	/// <summary>Every heap's reserved and used bytes together.</summary>
	static (long Reserved, long Used) Memory( Borealis.Vulkan.Device device )
	{
		System.Span<Borealis.Vulkan.MemoryHeapBudget> heaps = stackalloc Borealis.Vulkan.MemoryHeapBudget[16];
		var count = device.GetMemoryHeaps( heaps );
		long reserved = 0, used = 0;
		foreach ( var heap in heaps[..count] )
		{
			reserved += heap.Reserved;
			used += heap.Used;
		}

		return (reserved, used);
	}

	/// <summary>
	/// A map in a scene with models on it and 48 MiB of textures uploaded for them (a load's burst of upload pages), drawn for a
	/// while through a camera, then the scene destroyed.
	/// </summary>
	static void LoadDrawAndUnload( BorealisVulkanRenderBackend borealis, int cycle )
	{
		var scene = new Scene();
		var textures = new List<Texture>();
		try
		{
			using var scope = scene.Push();
			var map = new SceneMap( scene.SceneWorld, "maps/dev/preview_flat.vmap" );
			Assert.IsTrue( map.IsValid, "the map loads" );

			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.WorldPosition = new Vector3( -300, 0, 150 );
			camera.WorldRotation = Rotation.From( 20, 0, 0 );
			camera.BackgroundColor = Color.Black;
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

			var pixels = new byte[1024 * 1024 * 4];
			for ( int i = 0; i < 12; i++ )
			{
				System.Array.Fill( pixels, (byte)(cycle * 12 + i) );
				var texture = Texture.Create( 1024, 1024 ).WithData( pixels ).WithName( $"unload test {i}" ).Finish();
				textures.Add( texture );

				var material = Material.Create( $"unload test {cycle} {i}", "shaders/complex.shader" );
				material.Set( "Color", texture );
				var box = scene.CreateObject().Components.Create<ModelRenderer>();
				box.Model = Model.Load( "models/dev/box.vmdl" );
				box.MaterialOverride = material;
				box.WorldPosition = new Vector3( (i % 4) * 60, (i / 4) * 60 - 60, 0 );
			}

			using var bitmap = new Bitmap( Size, Size );
			for ( int frame = 0; frame < 120; frame++ )
			{
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				camera.RenderToBitmap( bitmap, false );
				EndFrame( borealis );
			}

			map.Delete();
		}
		finally
		{
			foreach ( var texture in textures ) texture.Dispose();
			scene.Destroy();
		}
	}

	/// <summary>
	/// Frames with nothing loaded for long enough that what's spare is trimmed: 24 of the device's 300-frame trim windows, enough
	/// for its extra spare upload pages to go (four quiet trims each, four at most) and its empty blocks after them.
	/// </summary>
	static void Idle( BorealisVulkanRenderBackend borealis )
	{
		for ( int window = 0; window < 24; window++ )
		{
			for ( int frame = 0; frame < 300; frame++ ) EndFrame( borealis );

			// Like the close pass, let the renderer drop idle views before collecting materials.
			// Their finalizers queue GPU releases which need more frames before the next collection.
			if ( window >= 4 ) continue;
			MainThread.RunQueues();
			System.GC.Collect();
			System.GC.WaitForPendingFinalizers();
			borealis.Device.TrimAfterGameClose();
		}
		borealis.WaitIdle();
	}

	static void EndFrame( BorealisVulkanRenderBackend borealis )
	{
		Application.FrameCount++;
		Sandbox.Rendering.SceneRenderer.BeginFrame();
		EngineLoop.DrainFrameEndDisposables();
		RenderTarget.EndOfFrame();
		EngineLoop.RunAsyncTasks();
		borealis.NextFrame();
	}
}
