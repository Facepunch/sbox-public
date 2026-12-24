using Borealis.Backend;
using Borealis.Backend.Upscalers;
using Borealis.Gpu;
using Borealis.Shaders;
using Borealis.Vulkan;
using System.Numerics;

namespace BorealisVulkanTests;

/// <summary>
/// The temporal upscalers on a Borealis.Vulkan device (<see cref="TemporalUpscaler"/>, <c>borealis_upscalers</c>): FSR3 and DLSS upscale
/// a flat colour into their outputs, recorded into a list of the device's, with validation clean. DLSS isn't made on any GPU
/// but NVIDIA's. Inconclusive where the library isn't built (not Windows).
/// </summary>
[TestClass, DoNotParallelize]
public class TemporalUpscalerTests : GpuTest
{
	protected override bool DlssExtensions => true;

	const int RenderSize = 32, DisplaySize = 64;

	[TestMethod]
	public void Fsr3UpscalesIntoItsOutput()
	{
		if ( !TemporalUpscaler.Available ) Missing.Content( "borealis_upscalers isn't built" );

		// FidelityFX's Vulkan backend puts its images only in device-local memory the host can't map: without any it failed
		// part way through making the context and left what it had made on the device. Refused before anything is made, so
		// the device is left clean (checked as it's destroyed)
		if ( !Device.Adapter.HostHiddenMemory )
		{
			using var refused = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
			Assert.IsNull( refused );
			Assert.Inconclusive( "The device has no device-local memory the host can't map (Lavapipe's is all host-visible), which FidelityFX's Vulkan backend needs" );
		}

		// What the library says as it makes the context, so a refusal says why
		var messages = new List<string>();
		var told = TemporalUpscaler.Message;
		TemporalUpscaler.Message = ( _, text ) =>
		{
			lock ( messages ) messages.Add( text );
		};
		TemporalUpscaler upscaler;
		try
		{
			upscaler = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
		}
		finally
		{
			TemporalUpscaler.Message = told;
		}

		using var made = upscaler;
		Assert.IsNotNull( upscaler, "FSR3 runs on every Vulkan 1.3 GPU: " + string.Join( "; ", messages ) );
		Assert.AreEqual( 8 * 4, upscaler.JitterPhaseCount, "FidelityFX's 8 * (display / render)^2" );

		CheckOutput( upscaler );
	}

	[TestMethod]
	[DataRow( TemporalUpscalerKind.Fsr3 )]
	[DataRow( TemporalUpscalerKind.Dlss )]
	public void AllQualityPresetsPreserveColour( TemporalUpscalerKind kind )
	{
		if ( !TemporalUpscaler.Supports( Device, kind ) ) Assert.Inconclusive( $"{kind} unavailable" );

		var previous = TemporalUpscaler.Message;
		TemporalUpscaler.Message = ( _, text ) => TestContext.WriteLine( text );
		try
		{
			// Ultra performance through native AA, including the fractional scales rounded down by the renderer.
			foreach ( var render in new[] { 426, 640, 752, 853, 1280 } )
				CheckPreset( kind, render );
		}
		finally
		{
			TemporalUpscaler.Message = previous;
		}
	}

	void CheckPreset( TemporalUpscalerKind kind, int render )
	{
		using var upscaler = TemporalUpscaler.Create( Device, kind, (render, render), (1280, 1280) );
		Assert.IsNotNull( upscaler, $"{kind} at {render}" );
		CheckOutput( upscaler );
	}

	void CheckOutput( TemporalUpscaler upscaler )
	{
		var render = upscaler.RenderSize.Width;
		var display = upscaler.DisplaySize.Width;
		var list = Device.BeginCommandList( QueueType.Graphics, upscaler.Kind.ToString() );
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var context = new GraphicsContext( Device, drawer, list );
		var color = context.CreateTarget( render, render, Format.RGBA16Float, name: "Colour" );
		var motion = context.CreateTarget( render, render, Format.RGBA16Float, name: "Motion vectors" );
		var output = context.CreateTarget( display, display, Format.RGBA16Float, name: "Output" );
		var depthInfo = TextureInfo.RenderTarget( render, render, Format.D32Float, name: "Depth" );
		depthInfo.Usage |= TextureUsage.Sampled;
		var depth = Device.CreateTexture( depthInfo );
		context.Track( depth, ImageLayout.Undefined );

		context.SetTarget( color );
		context.Clear( new Vector4( 0.5f, 0.25f, 0.125f, 1 ) );
		context.SetTarget( motion );
		context.Clear( Vector4.Zero );
		context.SetTarget( default, depth );
		context.ClearDepth();

		// A few frames, the jitter moving on as a camera's does: under FidelityFX's limit of dispatches whose image views it
		// keeps (FFX_MAX_QUEUED_FRAMES, 4), as one list holds them all
		for ( var i = 0; i < 3; i++ )
		{
			var (x, y) = upscaler.Jitter( i );
			var frame = new TemporalUpscaler.Frame { JitterX = x, JitterY = y, Sharpness = 0.5f, FrameTimeDeltaMs = 16.6f, CameraNear = 1, CameraFar = 1000, CameraFovVertical = 1.2f, Reset = i == 0 };
			Assert.IsTrue( upscaler.Dispatch( context, color, depth, motion, output, frame ), $"frame {i}" );
		}

		var readback = Device.CreateBuffer( new BufferInfo { Size = (uint)(display * display * 8), Memory = MemoryLocation.Readback, Name = "Readback" } );
		context.CopyToBuffer( output, readback );
		Device.Wait( Device.Submit( context.List ) );
		var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>( Device.Map( readback ) );

		foreach ( var (px, py) in (ReadOnlySpan<(int, int)>)[(0, 0), (display / 2, display / 3), (display - 1, display - 1)] )
		{
			var i = (py * display + px) * 4;
			Assert.AreEqual( 0.5f, (float)pixels[i], 0.03f, $"red at {px}, {py}" );
			Assert.AreEqual( 0.25f, (float)pixels[i + 1], 0.03f, $"green at {px}, {py}" );
			Assert.AreEqual( 0.125f, (float)pixels[i + 2], 0.03f, $"blue at {px}, {py}" );
		}

		Device.WaitIdle();
		context.Release();
		Device.Destroy( depth );
		Device.Destroy( readback );
	}

	[TestMethod]
	public void DlssOnlyOnNvidia()
	{
		if ( !TemporalUpscaler.Available ) Missing.Content( "borealis_upscalers isn't built" );
		if ( Device.Adapter.VendorId == 0x10DE ) Assert.Inconclusive( "An NVIDIA GPU: DLSS may run here" );

		Assert.IsFalse( TemporalUpscaler.Supports( Device, TemporalUpscalerKind.Dlss ), "what the settings offer" );
		Assert.AreEqual( Device.Adapter.HostHiddenMemory, TemporalUpscaler.Supports( Device, TemporalUpscalerKind.Fsr3 ), "FSR3 wherever the device has memory the host can't map" );
		using var dlss = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Dlss, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
		Assert.IsNull( dlss );
		Assert.AreEqual( 0, TemporalUpscaler.DlssDeviceExtensions( Device.Native.Instance, Device.Native.PhysicalDevice ).Count );
	}

	/// <summary>
	/// The library works on one device at a time, and a context's images are destroyed through the device it loaded: while
	/// a context made on one device is live, one asked for on another is refused rather than switching the library's
	/// device under it; once the first device's contexts are gone, the other device's is made. Interleaved, every context
	/// is destroyed while the library is on its own device.
	/// </summary>
	[TestMethod]
	public void ContextsKeepTheLibraryOnTheirDevice()
	{
		if ( !TemporalUpscaler.Available ) Missing.Content( "borealis_upscalers isn't built" );
		if ( !Device.Adapter.HostHiddenMemory ) Assert.Inconclusive( "FidelityFX's Vulkan backend needs device-local memory the host can't map" );

		Device other = null;
		TemporalUpscaler first = null, again = null, refused = null, later = null;
		try
		{
			try
			{
				other = Device.Create( new DeviceOptions { ApplicationName = "Borealis.Vulkan.Test second device", Presentation = false } );
			}
			catch ( GpuException e )
			{
				Missing.Gpu( e.Message );
			}

			var live = TemporalUpscaler.LiveContexts;
			first = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
			Assert.IsNotNull( first );
			refused = TemporalUpscaler.Create( other, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );

			// Before the fix it was made, the library moved to the other device: destroyed there first, and the library
			// brought back to this device by another context, so the first is still destroyed through its own
			if ( refused is not null )
			{
				refused.Dispose();
				refused = null;
				using var back = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
				first.Dispose();
				first = null;
				Assert.Fail( "a context was made on another device while this device's was live" );
			}

			Assert.AreEqual( live + 1, TemporalUpscaler.LiveContexts );
			again = TemporalUpscaler.Create( Device, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
			Assert.IsNotNull( again, "another on the same device is made" );
			first.Dispose();
			first = null;
			using ( var stillRefused = TemporalUpscaler.Create( other, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) ) ) Assert.IsNull( stillRefused, "still refused while one is live" );
			again.Dispose();
			again = null;
			Assert.AreEqual( live, TemporalUpscaler.LiveContexts );

			later = TemporalUpscaler.Create( other, TemporalUpscalerKind.Fsr3, (RenderSize, RenderSize), (DisplaySize, DisplaySize) );
			Assert.IsNotNull( later, "made on the other device once this one's are gone" );
		}
		finally
		{
			later?.Dispose();
			refused?.Dispose();
			again?.Dispose();
			first?.Dispose();
			other?.WaitIdle();
			other?.Dispose();
		}
	}
}
