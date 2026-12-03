using System;
using System.Collections.Generic;
using System.Linq;

namespace EngineTests;

/// <summary>
/// Game code's model draws in a custom object's block on Borealis.Vulkan going GPU-driven (<c>BorealisVulkanRenderBackend.GameDraws</c>,
/// on by default): queued and drawn in order with the draws around them, each with the state it
/// was made with, and drawing what the CPU-driven way draws. Run with <c>SBOX_TEST_GRAPHICS_ARGS=-borealisvulkan-validation
/// -borealisvulkan-syncvalidation</c> to check the hand-offs between the graphics context and the frame's context too.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisVulkanGameDrawsTest
{
	const int Size = 64;

	static readonly Vector4 White = new( 1, 1, 1, 0 );

	/// <summary>The box model's one material (<c>materials/dev/primary_white.vmat</c>, standard.shader), whose tint code sets.</summary>
	static Material BoxMaterial( Model model ) => model.MeshInfo.Meshes[0].DrawCalls[0].Material;

	/// <summary>
	/// A custom object (casting shadows, so its draws go in depth-only blocks too) drawing the box: three boxes, the middle one
	/// twice at one place with its material's tint changed from red to green between (equal depth: the later draw shows, so
	/// the queue must go before the change and keep the order), and a model made in code among them (drawn from the mesh the
	/// scene makes of it). Every model draw of every block is queued, none is left or drawn CPU-driven, and the frame is the
	/// CPU-driven one.
	/// </summary>
	[TestMethod]
	public void CustomObjectModelDrawsDrawGpuDrivenAsCpuDriven()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var made = Model.Builder.AddMesh( PlaneMesh() ).Create();
		var material = BoxMaterial( model );
		var drawCalls = model.MeshInfo.Meshes.Sum( m => m.DrawCalls.Length );
		var step = model.Bounds.Size.y * 1.25f;
		int renders = 0;

		var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
		{
			renders++;
			material.Set( "g_vColorTint", new Vector4( 1, 1, 1, 0 ) );
			Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
			material.Set( "g_vColorTint", new Vector4( 1, 0, 0, 0 ) );
			Graphics.DrawModel( model, Transform.Zero );
			Graphics.DrawModel( made, new Transform( new Vector3( 0, 0, -step ) ) );
			material.Set( "g_vColorTint", new Vector4( 0, 1, 0, 0 ) );
			Graphics.DrawModel( model, Transform.Zero );
			Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ) );
		}, () => renders = 0, out var validation );

		try
		{
			Assert.IsTrue( renders > 0, "the custom object drew in the last frame" );
			Assert.AreEqual( (4 * drawCalls + 1) * renders, backend.GameDrawsQueued, $"every box and plane draw of the last frame's {renders} blocks was queued (CPU-driven: {Reasons( backend )})" );
			Assert.AreEqual( 0, backend.GameDrawsLeft, "and the device drew every one" );
			Assert.AreEqual( 0, backend.GameDrawsCpuDriven.Values.Sum(), $"none drew CPU-driven ({Reasons( backend )})" );
			Assert.AreEqual( 0, validation, "no validation errors" );
			Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
			var (red, green) = MiddleColour( gpuDriven );
			Assert.IsTrue( green > red * 2, $"the middle box is the later draw's green ({red}, {green})" );
		}
		finally
		{
			material.Set( "g_vColorTint", White );
		}
	}

	/// <summary>
	/// A count of instances (<c>Graphics.DrawModelInstanced( model, count )</c>, as the terrain clipmap draws its tiers) after values
	/// set on the block, twice with the block set again between (as the clipmap sets each tier's meshlets): both are queued
	/// with the block's values as their own, setting the block for the second doesn't draw the first (one flush a block), and
	/// the frame is the CPU-driven one. Each instance reads its index where a transform slot would be, in both ways.
	/// </summary>
	[TestMethod]
	public void CountsOfInstancesAfterBlockValuesDrawGpuDrivenAsCpuDriven()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var drawCalls = model.MeshInfo.Meshes.Sum( m => m.DrawCalls.Length );
		var step = model.Bounds.Size.y * 1.25f;
		int renders = 0;

		var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
		{
			renders++;
			Graphics.Attributes.Set( "GameDrawsBlockValue", 1.0f );
			Graphics.DrawModelInstanced( model, 2 );
			Graphics.Attributes.Set( "GameDrawsBlockValue", 2.0f );
			Graphics.DrawModelInstanced( model, 3 );
		}, () => renders = 0, out var validation );

		Assert.IsTrue( renders > 0, "the custom object drew in the last frame" );
		Assert.AreEqual( 2 * drawCalls * renders, backend.GameDrawsQueued, $"both counts of every block were queued (CPU-driven: {Reasons( backend )})" );
		Assert.AreEqual( 0, backend.GameDrawsLeft, "and the device drew every one" );
		Assert.AreEqual( renders, backend.GameDrawFlushes, "setting the block again drew nothing: one flush a block" );
		Assert.AreEqual( 0, validation, "no validation errors" );
		Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
	}

	/// <summary>
	/// A count of instances is the custom object's: an object moved off the origin (its transform at a slot after the scene's
	/// floor, another object's in the next slot) drawing two instances of the box draws both where it is, the same frame as
	/// the box drawn at the object's transform: GPU-driven, CPU-driven, and left CPU-driven by the device. (Before, the GPU-driven draw
	/// read the frame's first transform, and the CPU-driven ones read the next slot's for the second instance.)
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ACountOfInstancesIsTheObjects( bool left )
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var at = new Transform( new Vector3( 0, step, step * 0.5f ) );
		try
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = left;
			var (countCpuDriven, countDriven) = Frames( backend, model, step, obj => Graphics.DrawModelInstanced( model, 2 ), null, out var validation, second: obj => { }, at: at );
			Assert.AreEqual( 0, backend.GameDrawsCpuDriven.Values.Sum(), $"the count was queued ({Reasons( backend )})" );
			Assert.AreEqual( left, backend.GameDrawsLeft > 0, "the device left it when told to" );
			var (placedCpuDriven, placedDriven) = Frames( backend, model, step, obj => Graphics.DrawModel( model, at ), null, out var placedValidation, second: obj => { }, at: at );

			Assert.AreEqual( 0, validation + placedValidation, "no validation errors" );
			Compare( placedCpuDriven, countCpuDriven, "CPU-driven: both instances draw the box at the object" );
			Compare( placedDriven, countDriven, left ? "left CPU-driven: both instances draw the box at the object" : "GPU-driven: both instances draw the box at the object" );
		}
		finally
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = false;
		}
	}

	/// <summary>
	/// A count of instances drawn CPU-driven (game draws switched to CPU-driven between the two draws: no attribute written, which
	/// would draw the queue itself) draws after the draw queued before it in the block, which is still queued when the count
	/// is asked for: the queue's call is recorded first.
	/// </summary>
	[TestMethod]
	public void ACpuDrivenCountOfInstancesDrawsAfterTheQueue()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var recorded = new List<string>();
		var record = false;
		try
		{
			BorealisVulkanRenderBackend.RecordedForTest = what => { if ( record ) recorded.Add( what ); };
			Frames( backend, model, step, obj =>
			{
				var was = BorealisVulkanRenderBackend.GameDrawsGpuDriven;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
				if ( record ) recorded.Add( $"pending {backend.GameDrawsPending}" );
				BorealisVulkanRenderBackend.GameDrawsGpuDriven = false;
				Graphics.DrawModelInstanced( model, 1 );
				BorealisVulkanRenderBackend.GameDrawsGpuDriven = was;
			}, () => record = true, out var validation, shadows: false );

			Assert.IsTrue( backend.GameDrawsCpuDriven.GetValueOrDefault( "game draw: CPU-driven by choice" ) > 0, $"the count drew CPU-driven ({Reasons( backend )})" );
			var cpuDriven = recorded.IndexOf( "CPU-driven" );
			Assert.IsTrue( cpuDriven >= 2 && recorded[cpuDriven - 2] == "pending 1" && recorded[cpuDriven - 1] == "flush", $"the box was still queued when the count was asked for, and the queue's call is recorded before the CPU-driven count: {string.Join( ", ", recorded )}" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			BorealisVulkanRenderBackend.RecordedForTest = null;
		}
	}

	/// <summary>Runs a draw in an object's before-render callback (a renderer's <c>ExecuteBefore</c>).</summary>
	sealed class BeforeRender( Action draw ) : SceneObject.SceneObjectCallbacks
	{
		public bool IsValid => true;
		public void OnBeforeObjectRender() => draw();
		public void OnAfterObjectRender() { }
	}

	/// <summary>
	/// A count of instances in a draw callback of an ordinary model, drawn right after a custom object moved off the origin,
	/// isn't taken as that object's (the callback's block lends no object's instance): it stays CPU-driven, saying so, and isn't
	/// queued at the custom object's slot.
	/// </summary>
	[TestMethod]
	public void ACountOfInstancesInADrawCallbackIsNoObjects()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var at = new Transform( new Vector3( 0, step, step * 0.5f ) );
		var callbacks = 0;
		Frames( backend, model, step, obj => Graphics.DrawModel( model, at ), null, out var validation, shadows: false, at: at, setup: world =>
		{
			var owner = new SceneModel( world, model, new Transform( new Vector3( 0, -step, 0 ) ) );
			owner.Flags.WantsExecuteBefore = true;
			owner.CallbackTarget = new BeforeRender( () =>
			{
				callbacks++;
				Graphics.DrawModelInstanced( model, 1 );
			} );
		} );

		Assert.IsTrue( callbacks > 0, "the callback ran" );
		Assert.IsTrue( backend.GameDrawsCpuDriven.GetValueOrDefault( "game draw: a count of instances outside an object's block" ) > 0, $"the callback's count isn't an object's ({Reasons( backend )})" );
		Assert.AreEqual( 0, validation, "no validation errors" );
	}

	/// <summary>
	/// A queued draw that read values set on the block, left to the CPU-driven way, lowers under the block as it was when it
	/// was queued: a texture game code sets on the block after it isn't in the block its fallback reads, and its own value is.
	/// </summary>
	[TestMethod]
	public void AFallbackReadsTheBlockItWasQueuedWith()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var mine = new StringToken( "GameDrawsMine" ).Value;
		var later = new StringToken( "GameDrawsLater" ).Value;
		var fallbacks = new List<(bool Mine, bool Later)>();
		try
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = true;
			BorealisVulkanRenderBackend.FallbackBlockForTest = block =>
			{
				var names = new HashSet<uint>();
				foreach ( var (name, _) in block.Managed.Values ) names.Add( name );
				fallbacks.Add( (names.Contains( mine ), names.Contains( later )) );
			};
			Frames( backend, model, step, obj =>
			{
				Graphics.Attributes.Set( "GameDrawsMine", 1.0f );
				Graphics.DrawModelInstanced( model, 1 );
				Graphics.Attributes.Set( "GameDrawsLater", Texture.White );
			}, () => fallbacks.Clear(), out var validation, shadows: false );

			Assert.IsTrue( fallbacks.Count > 0, "the device left the draw" );
			Assert.IsTrue( fallbacks.All( f => f.Mine && !f.Later ), $"each fallback read the block with its value and without the later texture ({string.Join( ", ", fallbacks )})" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = false;
			BorealisVulkanRenderBackend.FallbackBlockForTest = null;
		}
	}

	/// <summary>
	/// A model made in code drawn only in the frame it's made draws, with the device making models asynchronously (as the game
	/// does): read back while the scene makes its mesh, CPU-driven. A new plane each frame, each drawn once: the frame shows it.
	/// </summary>
	[TestMethod]
	public void AModelMadeInCodeDrawnOnceDraws()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }
		if ( backend.Services is not Borealis.Backend.BackendDevice device ) { Assert.Inconclusive( "no Borealis.Vulkan device" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var async = device.AsyncModels;
		try
		{
			BorealisVulkanRenderBackend.KeepAsyncModelsForTest = true;
			device.AsyncModels = true;
			var (_, without) = Frames( backend, model, step, obj => { }, null, out _, shadows: false );
			var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
			{
				var made = Model.Builder.AddMesh( PlaneMesh() ).Create();
				Graphics.DrawModel( made, new Transform( new Vector3( 0, 0, -step ) ) );
			}, null, out var validation, shadows: false );

			Assert.IsTrue( backend.GameDrawsCpuDriven.GetValueOrDefault( "game draw: a model made in code (read back)" ) > 0, $"each new plane drew read back ({Reasons( backend )})" );
			var shown = 0;
			for ( int i = 0; i < without.Length; i++ ) shown += System.Math.Abs( without[i].r - gpuDriven[i].r ) + System.Math.Abs( without[i].g - gpuDriven[i].g ) > 0.05f ? 1 : 0;
			// White on the white floor, so few pixels change; nothing does when the plane isn't drawn (the scene is still)
			Assert.IsTrue( shown > 8, $"the plane drew ({shown} pixels)" );
			Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			device.AsyncModels = async;
			BorealisVulkanRenderBackend.KeepAsyncModelsForTest = false;
		}
	}

	/// <summary>
	/// What the device leaves draws CPU-driven with the state it was queued with: changing a set or material a queued draw reads
	/// draws the queue first. The left box is queued, then a draw of many instances (which grows the instance ids the CPU-driven
	/// draws read; the left box's are made only when it's drawn), then its attributes are set again and its material changed
	/// (each drawing the queue first), then the right box queued; every batch is left to the CPU-driven way. Both boxes draw,
	/// with no validation errors. (No compiled model's shader reads a colour from attributes, so the values themselves aren't
	/// seen here; the CPU-driven way of one material reads its last values anyway.)
	/// </summary>
	[TestMethod]
	public void DrawsTheDeviceLeavesKeepTheirState()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var material = BoxMaterial( model );
		var attributes = RenderAttributes.CreateManaged();
		var step = model.Bounds.Size.y * 1.25f;
		var many = new Transform[70000];
		Array.Fill( many, new Transform( new Vector3( 0, 0, -step * 8 ) ) );
		int blocks = 0, attributeFlushes = 0, materialFlushes = 0;

		BorealisVulkanRenderBackend.LeaveGameDrawsForTest = true;
		try
		{
			var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
			{
				attributes.Set( "Seen", 1.0f );
				var queued = backend.GameDrawsQueued;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ), attributes );
				Graphics.DrawModelInstanced( model, many, attributes );
				var wasQueued = backend.GameDrawsQueued != queued;
				if ( wasQueued ) blocks++;

				var flushes = backend.GameDrawFlushes;
				attributes.Set( "Seen", 2.0f );
				if ( wasQueued && backend.GameDrawFlushes == flushes + 1 ) attributeFlushes++;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ), attributes );
				wasQueued = backend.GameDrawsQueued != queued;
				flushes = backend.GameDrawFlushes;
				material.Set( "g_vColorTint", new Vector4( 0.5f, 0.5f, 0.5f, 0 ) );
				if ( wasQueued && backend.GameDrawFlushes == flushes + 1 ) materialFlushes++;
				material.Set( "g_vColorTint", White );
			}, null, out var validation );

			Assert.IsTrue( blocks > 0, $"the boxes were queued (CPU-driven: {Reasons( backend )})" );
			Assert.IsTrue( backend.GameDrawsLeft > 0, "the device left the queued draws" );
			Assert.AreEqual( blocks, attributeFlushes, "setting the queued draws' attributes drew them first" );
			Assert.AreEqual( blocks, materialFlushes, "changing their material drew them first" );
			Assert.AreEqual( 0, validation, "no validation errors" );
			Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
			var (leftRed, _, rightRed, _) = Halves( gpuDriven );
			var (emptyRed, _, _, _) = Halves( new Color[Size * Size] );
			Assert.IsTrue( leftRed > emptyRed && rightRed > emptyRed, $"both boxes drew ({leftRed}, {rightRed})" );
		}
		finally
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = false;
			material.Set( "g_vColorTint", White );
		}
	}

	/// <summary>
	/// A buffer written in the block after a queued draw is written after it: the queue goes before the write (which the draw
	/// may read), not after it.
	/// </summary>
	[TestMethod]
	public void BufferWritesInTheBlockGoAfterTheQueuedDraws()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		using var buffer = new GpuBuffer<uint>( 64 );
		int writes = 0, flushedFirst = 0;
		Frames( backend, model, model.Bounds.Size.y, obj =>
		{
			var queued = backend.GameDrawsQueued;
			Graphics.DrawModel( model, Transform.Zero );
			var before = backend.GameDrawFlushes;
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );

			// Only where the draw was queued (GPU-driven frames)
			if ( backend.GameDrawsQueued == queued ) return;
			writes++;
			if ( backend.GameDrawFlushes == before + 1 ) flushedFirst++;
		}, null, out var validation );

		Assert.IsTrue( writes > 0, "the custom object wrote the buffer" );
		Assert.AreEqual( writes, flushedFirst, "each write drew the queued draw first" );
		Assert.AreEqual( 0, validation, "no validation errors" );
	}

	/// <summary>
	/// A texture a queued draw samples, updated in the block after it: the update draws the queue first, so the box drawn
	/// before it shows the texture's red and the box drawn after its green, as the CPU-driven draws do (before, the queue drew
	/// after the update: no red).
	/// </summary>
	[TestMethod]
	public void TextureUpdatesInTheBlockGoAfterTheQueuedDraws()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var material = BoxMaterial( model );
		var step = model.Bounds.Size.y * 1.25f;
		using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithData( Solid( new Color32( 255, 255, 255, 255 ) ) ).Finish();
		var red = Solid( new Color32( 255, 0, 0, 255 ) );
		var green = Solid( new Color32( 0, 255, 0, 255 ) );
		var previous = material.GetTexture( "Color" );
		material.Set( "Color", texture );
		int updates = 0, flushedFirst = 0;
		try
		{
			var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
			{
				texture.Update( red );
				var queued = backend.GameDrawsQueued;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ) );
				var before = backend.GameDrawFlushes;
				var drewQueued = backend.GameDrawsQueued != queued;
				texture.Update( green );
				Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
				if ( !drewQueued ) return;
				updates++;
				if ( backend.GameDrawFlushes == before + 1 ) flushedFirst++;
			}, null, out var validation, shadows: false );

			Assert.IsTrue( updates > 0, "the second update came after a queued draw" );
			// The ground shares the box's material, so it's green too: the box drawn before the update is the only red
			Assert.IsTrue( cpuDriven.Count( c => c.r > c.g * 3 && c.r > 0.2f ) > 10, "CPU-driven: the box drawn before the update is red" );
			Assert.IsTrue( gpuDriven.Count( c => c.r > c.g * 3 && c.r > 0.2f ) > 10, "the box drawn before the update is red" );
			Assert.IsTrue( gpuDriven.Count( c => c.g > c.r * 3 && c.g > 0.2f ) > 10, "the box drawn after it is green" );
			Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
			Assert.AreEqual( updates, flushedFirst, "each update drew the queued draw first" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			if ( previous is not null ) material.Set( "Color", previous );
		}
	}

	/// <summary>
	/// A game draw of lines, points or strips stays CPU-driven (<see cref="BorealisVulkanRenderBackend.TopologyCpuDriven"/>): GPU-driven
	/// draws are triangle lists, so a strip of four indices would draw one triangle there rather than two.
	/// </summary>
	[TestMethod]
	public void OnlyTriangleListsGoGpuDriven()
	{
		Assert.IsNull( BorealisVulkanRenderBackend.TopologyCpuDriven( Borealis.Vulkan.PrimitiveTopology.TriangleList ), "triangle lists queue" );
		foreach ( var topology in new[] { Borealis.Vulkan.PrimitiveTopology.TriangleStrip, Borealis.Vulkan.PrimitiveTopology.LineList, Borealis.Vulkan.PrimitiveTopology.LineStrip, Borealis.Vulkan.PrimitiveTopology.PointList } )
			Assert.IsNotNull( BorealisVulkanRenderBackend.TopologyCpuDriven( topology ), $"{topology} stays CPU-driven" );
	}

	/// <summary>
	/// Two draws with the same attributes, holding a texture a view draws into: the first queued while capture A backs it,
	/// the second after capture B replaced A. Finding B for the second draws the queue first, so the first draws with A as it
	/// was queued; then the attributes bind B.
	/// </summary>
	[TestMethod]
	public void QueuedDrawsKeepTheCaptureTheyWereQueuedWith()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		var desc = new Borealis.TextureDesc { Width = 4, Height = 4, Depth = 1, Format = Borealis.TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true };
		using var first = backend.Services.CreateTexture( desc, "capture A" );
		using var second = backend.Services.CreateTexture( desc, "capture B" );
		using var target = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithData( Solid( new Color32( 255, 255, 255, 255 ) ) ).Finish();
		var attributes = RenderAttributes.CreateManaged();
		attributes.Set( "ViewTexture", target );
		int pairs = 0, flushedFirst = 0, boundSecond = 0;
		try
		{
			Frames( backend, model, step, obj =>
			{
				Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, first );
				var queued = backend.GameDrawsQueued;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ), attributes );
				if ( backend.GameDrawsQueued == queued ) return;
				var before = backend.GameDrawFlushes;
				Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, second );
				Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ), attributes );
				pairs++;
				if ( backend.GameDrawFlushes == before + 1 ) flushedFirst++;
				var bound = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
				if ( ReferenceEquals( bound?.Get( new StringToken( "ViewTexture" ) ), second ) ) boundSecond++;
			}, null, out var validation, shadows: false );

			Assert.IsTrue( pairs > 0, "the first draw was queued" );
			Assert.AreEqual( pairs, flushedFirst, "the capture's replacement drew the queued draw first" );
			Assert.AreEqual( pairs, boundSecond, "then the attributes bind the new capture" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			Sandbox.Rendering.Bridge.MirrorContent.ReleaseCapture( target );
		}
	}

	/// <summary>
	/// A texture a view drew, taken back by the engine for an update in the block after a draw reading it was queued: the
	/// queue draws before the texture leaves the view, so a draw the device leaves to its CPU-driven way still reads the view's
	/// capture, as it was queued (every batch left here, <see cref="BorealisVulkanRenderBackend.LeaveGameDrawsForTest"/>).
	/// </summary>
	[TestMethod]
	public void UpdatesTakeAViewsTextureBackAfterTheQueuedDraws()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var desc = new Borealis.TextureDesc { Width = 4, Height = 4, Depth = 1, Format = Borealis.TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true };
		using var capture = backend.Services.CreateTexture( desc, "view's capture" );
		using var target = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithData( Solid( new Color32( 255, 255, 255, 255 ) ) ).Finish();
		var attributes = RenderAttributes.CreateManaged();
		attributes.Set( "ViewTexture", target );
		var green = Solid( new Color32( 0, 255, 0, 255 ) );
		var stillQueued = new List<int>();
		int updates = 0;
		BorealisVulkanRenderBackend.LeavingViewForTest = ( texture, queued ) => { if ( ReferenceEquals( texture, target ) ) stillQueued.Add( queued ); };
		BorealisVulkanRenderBackend.LeaveGameDrawsForTest = true;
		try
		{
			Frames( backend, model, model.Bounds.Size.y, obj =>
			{
				Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, capture );
				var queued = backend.GameDrawsQueued;
				Graphics.DrawModel( model, Transform.Zero, attributes );
				if ( backend.GameDrawsQueued == queued ) return;
				updates++;
				target.Update( green );
			}, null, out var validation, shadows: false );

			Assert.IsTrue( updates > 0, "an update followed a queued draw" );
			Assert.IsTrue( stillQueued.Count >= updates, $"each update took the texture back from the view ({stillQueued.Count} of {updates})" );
			Assert.IsTrue( stillQueued.All( n => n == 0 ), $"with nothing queued then ({string.Join( ", ", stillQueued )})" );
			Assert.IsTrue( backend.GameDrawsLeft > 0, "the device left the draws to their CPU-driven way" );
			Assert.AreEqual( 0, validation, "no validation errors" );
		}
		finally
		{
			BorealisVulkanRenderBackend.LeaveGameDrawsForTest = false;
			BorealisVulkanRenderBackend.LeavingViewForTest = null;
			Sandbox.Rendering.Bridge.MirrorContent.ReleaseCapture( target );
		}
	}

	/// <summary>
	/// A compiled model's draw is kept when it has the indices its topology draws anything with (a point one, a line two, a
	/// triangle three), not three for every topology, which dropped single points and lines before they reached the draw.
	/// </summary>
	[TestMethod]
	public void EachTopologyKeepsItsFewestIndices()
	{
		Assert.AreEqual( 1, BorealisVulkanRenderBackend.MinimumIndices( Graphics.PrimitiveType.Points ) );
		Assert.AreEqual( 2, BorealisVulkanRenderBackend.MinimumIndices( Graphics.PrimitiveType.Lines ) );
		Assert.AreEqual( 2, BorealisVulkanRenderBackend.MinimumIndices( Graphics.PrimitiveType.LineStrip ) );
		Assert.AreEqual( 3, BorealisVulkanRenderBackend.MinimumIndices( Graphics.PrimitiveType.Triangles ) );
		Assert.AreEqual( 3, BorealisVulkanRenderBackend.MinimumIndices( Graphics.PrimitiveType.TriangleStrip ) );
	}

	static byte[] Solid( Color32 color )
	{
		var data = new byte[4 * 4 * 4];
		for ( int i = 0; i < data.Length; i += 4 ) (data[i], data[i + 1], data[i + 2], data[i + 3]) = (color.r, color.g, color.b, color.a);
		return data;
	}

	/// <summary>
	/// Two custom objects drawn one after the other in one block (a run): the second binds the view's target again before it
	/// draws (<c>BorealisVulkanView.Bind</c>), which changes nothing, so the first's queued draw stays queued and both go in one
	/// GPU-driven call at the block's end: one flush a block, and the frame the CPU-driven one.
	/// </summary>
	[TestMethod]
	public void RebindingTheBoundTargetKeepsTheQueue()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var drawCalls = model.MeshInfo.Meshes.Sum( m => m.DrawCalls.Length );
		var step = model.Bounds.Size.y * 1.25f;
		int firsts = 0, seconds = 0, keptAcross = 0, flushesAfterFirst = 0;
		var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
		{
			firsts++;
			Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ) );
			flushesAfterFirst = backend.GameDrawFlushes;
		}, () => firsts = seconds = keptAcross = 0, out var validation, obj =>
		{
			seconds++;
			if ( backend.GameDrawFlushes == flushesAfterFirst ) keptAcross++;
			Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
		} );

		Assert.IsTrue( firsts > 0 && firsts == seconds, $"both objects drew in each block ({firsts}, {seconds})" );
		Assert.AreEqual( 2 * drawCalls * firsts, backend.GameDrawsQueued, $"every draw was queued (CPU-driven: {Reasons( backend )})" );
		Assert.AreEqual( firsts, keptAcross, "the second object's bind of the same target kept the first's draw queued" );
		Assert.AreEqual( firsts, backend.GameDrawFlushes, "one GPU-driven call a block" );
		Assert.AreEqual( 0, validation, "no validation errors" );
		Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
	}

	/// <summary>
	/// A custom object queues a box, draws one into a render target of its own, then one into the frame again: binding the
	/// other target draws the queue first (it isn't the frame's), the box into its own target draws CPU-driven there, and
	/// binding the frame again records nothing of the queue; the block's end draws the last box. Two flushes a colour block;
	/// the own target has the middle box, and the frame is the CPU-driven one.
	/// </summary>
	[TestMethod]
	public void BindingAnotherTargetDrawsTheQueueFirst()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Vulkan" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var step = model.Bounds.Size.y * 1.25f;
		using var own = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "game draw's own target" );
		using var ownTarget = RenderTarget.From( own );
		int colourBlocks = 0, otherBlocks = 0, flushedAtSwitch = 0;
		var (cpuDriven, gpuDriven) = Frames( backend, model, step, obj =>
		{
			Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ) );
			if ( Graphics.LayerType is not (SceneLayerType.Opaque or SceneLayerType.Translucent) )
			{
				otherBlocks++;
				return;
			}

			colourBlocks++;
			var flushes = backend.GameDrawFlushes;
			Graphics.RenderTarget = ownTarget;
			if ( backend.GameDrawFlushes == flushes + 1 ) flushedAtSwitch++;
			Graphics.Clear( Color.Black );
			Graphics.DrawModel( model, Transform.Zero );
			Graphics.RenderTarget = null;
			Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
		}, () => colourBlocks = otherBlocks = flushedAtSwitch = 0, out var validation, shadows: false );

		Assert.IsTrue( colourBlocks > 0, "the object drew in a colour block" );
		Assert.AreEqual( colourBlocks, flushedAtSwitch, "binding its own target drew the queued box first" );
		Assert.AreEqual( colourBlocks, backend.GameDrawsCpuDriven.GetValueOrDefault( "game draw: into a target of its own" ), $"the box in its own target drew CPU-driven there ({Reasons( backend )})" );
		Assert.AreEqual( 2 * colourBlocks + otherBlocks, backend.GameDrawFlushes, "two flushes a colour block (at the switch and the end), one any other" );
		Assert.AreEqual( 0, validation, "no validation errors" );
		Compare( cpuDriven, gpuDriven, "the frame is the CPU-driven one" );
		var boxPixels = own.GetPixels().Count( p => p.r + p.g + p.b > 30 );
		Assert.IsTrue( boxPixels > Size * Size / 50, $"the middle box drew into the own target ({boxPixels} pixels)" );
	}

	/// <summary>
	/// The custom object's frame with game draws CPU-driven, then GPU-driven (the counters zeroed before the last frame, after
	/// <paramref name="lastFrame"/>), and the validation errors over both.
	/// </summary>
	static (Color[] CpuDriven, Color[] GpuDriven) Frames( BorealisVulkanRenderBackend backend, Model model, float step, Action<SceneObject> render, Action lastFrame, out int validation, Action<SceneObject> second = null, bool shadows = true, Transform? at = null, Action<SceneWorld> setup = null )
	{
		var world = new SceneWorld();
		var drawsGpuDriven = BorealisVulkanRenderBackend.GameDrawsGpuDriven;
		var errors = backend.ValidationErrors;
		try
		{
			_ = new SceneDirectionalLight( world, Rotation.From( 45, 30, 0 ), Color.White );
			_ = new SceneModel( world, model, new Transform( new Vector3( 0, 0, -step * 1.5f ), Rotation.Identity, new Vector3( 1, 8, 0.2f ) ) );
			var custom = new SceneCustomObject( world ) { Transform = at ?? Transform.Zero, Bounds = BBox.FromPositionAndSize( 0, step * 4 ) };
			custom.Flags.CastShadows = shadows;
			custom.RenderOverride = render;
			if ( second is not null )
			{
				var next = new SceneCustomObject( world ) { Transform = Transform.Zero, Bounds = BBox.FromPositionAndSize( 0, step * 4 ) };
				next.Flags.CastShadows = shadows;
				next.RenderOverride = second;
			}

			setup?.Invoke( world );

			using var camera = new SceneCamera( "game draws" ) { World = world, Position = new Vector3( -step * 4, 0, step ), Rotation = Rotation.From( 15, 0, 0 ), FieldOfView = 60, BackgroundColor = Color.Black };
			using var bitmap = new Bitmap( Size, Size );

			BorealisVulkanRenderBackend.GameDrawsGpuDriven = false;
			var cpuDriven = Frame( camera, bitmap, null );
			BorealisVulkanRenderBackend.GameDrawsGpuDriven = true;
			var gpuDriven = Frame( camera, bitmap, () =>
			{
				backend.GameDrawsQueued = backend.GameDrawsLeft = backend.GameDrawFlushes = 0;
				backend.GameDrawsCpuDriven.Clear();
				lastFrame?.Invoke();
			} );

			validation = backend.ValidationErrors - errors;
			return (cpuDriven, gpuDriven);
		}
		finally
		{
			BorealisVulkanRenderBackend.GameDrawsGpuDriven = drawsGpuDriven;
			world.Delete();
		}
	}

	/// <summary>A frame of <paramref name="camera"/>'s once its textures and pipelines are in, <paramref name="beforeLast"/> run before its last.</summary>
	static Color[] Frame( SceneCamera camera, Bitmap bitmap, Action beforeLast )
	{
		for ( int frame = 0; frame < 10; frame++ )
		{
			System.Threading.Thread.Sleep( 20 );
			if ( frame == 9 ) beforeLast?.Invoke();
			camera.RenderToBitmap( bitmap );
		}

		return bitmap.GetPixels();
	}

	static void Compare( Color[] a, Color[] b, string what )
	{
		var different = 0;
		for ( int i = 0; i < a.Length; i++ )
		{
			var d = System.Math.Abs( a[i].r - b[i].r ) + System.Math.Abs( a[i].g - b[i].g ) + System.Math.Abs( a[i].b - b[i].b );
			if ( d > 2.0f / 255 ) different++;
		}

		Assert.AreEqual( 0, different, what );
	}

	// The red and green summed over the middle fifth of the frame (the middle box)
	static (float Red, float Green) MiddleColour( Color[] pixels )
	{
		float red = 0, green = 0;
		for ( int y = Size * 2 / 5; y < Size * 3 / 5; y++ )
		{
			for ( int x = Size * 2 / 5; x < Size * 3 / 5; x++ )
			{
				red += pixels[y * Size + x].r;
				green += pixels[y * Size + x].g;
			}
		}

		return (red, green);
	}

	// Red and green summed over the left and right thirds (the boxes at +step and -step: the camera looks down +x, +y to its left)
	static (float LeftRed, float LeftGreen, float RightRed, float RightGreen) Halves( Color[] pixels )
	{
		float lr = 0, lg = 0, rr = 0, rg = 0;
		for ( int y = 0; y < Size; y++ )
		{
			for ( int x = 0; x < Size / 3; x++ )
			{
				lr += pixels[y * Size + x].r;
				lg += pixels[y * Size + x].g;
				rr += pixels[y * Size + Size - 1 - x].r;
				rg += pixels[y * Size + Size - 1 - x].g;
			}
		}

		return (lr, lg, rr, rg);
	}

	static string Reasons( BorealisVulkanRenderBackend backend ) => string.Join( ", ", backend.GameDrawsCpuDriven.Select( x => $"{x.Value} {x.Key}" ) );

	static Mesh PlaneMesh()
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 4, new List<Vertex>
		{
			new( new Vector3( -20, -20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 0, 0, 0, 0 ) ),
			new( new Vector3( 20, -20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 1, 0, 0, 0 ) ),
			new( new Vector3( 20, 20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 1, 1, 0, 0 ) ),
			new( new Vector3( -20, 20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 0, 1, 0, 0 ) ),
		} );
		mesh.CreateIndexBuffer( 6, new List<int> { 0, 1, 2, 0, 2, 3 } );
		mesh.Bounds = new BBox( new Vector3( -20, -20, -1 ), new Vector3( 20, 20, 1 ) );
		return mesh;
	}
}
