using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Numerics;

namespace BorealisVulkanTests;

/// <summary>
/// Hardware counters per GPU scope (<see cref="GpuCounters"/>): off unless asked for, what a selection names, how results
/// put a scope's occurrences together, and (on an AMD GPU with GPUPerfAPI) a scope sampled over a few frames.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GpuCounterTests : GpuTest
{
	[TestMethod]
	public void CountersAreOffUnlessAskedFor()
	{
		Assert.IsNull( new DeviceOptions().GpuCounters, "no -gpucounters or BOREALIS_VULKAN_COUNTERS in the test process" );
		Assert.IsNull( Device.Counters );

		// And the pass timer samples nothing
		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var list = Device.BeginCommandList( QueueType.Graphics, "Timed" );
		timer.ResetIn( list );
		var scope = timer.Begin( list, "Layer", PassTimer.ScopeKind.Pass );
		timer.End( list, scope );
		Device.Submit( list );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ASelectionNamesPresetsAndCounters()
	{
		var (names, list) = GpuCounters.Parse( null );
		CollectionAssert.AreEqual( GpuCounters.Presets["default"], names );
		Assert.IsFalse( list );

		(names, list) = GpuCounters.Parse( "list" );
		CollectionAssert.AreEqual( GpuCounters.Presets["default"], names );
		Assert.IsTrue( list );

		(names, list) = GpuCounters.Parse( "timing, L2CacheHit,GPUTime" );
		CollectionAssert.AreEqual( GpuCounters.Presets["timing"].Append( "L2CacheHit" ).ToList(), names, "named once each, in order" );
		Assert.IsFalse( list );
	}

	static readonly GpuCounterInfo[] Counters =
	[
		new( 0, "GPUTime", "Timing", "", GpuCounterUnit.Nanoseconds, true ),
		new( 1, "PSBusy", "Timing", "", GpuCounterUnit.Percentage, true ),
		new( 2, "PSPixelsOut", "PixelShader", "", GpuCounterUnit.Items, true ),
	];

	[TestMethod]
	public void AScopesOccurrencesAddUpAndItsSharesAreWeightedByTime()
	{
		// Two samples read; "Opaque" twice a frame (1 and 3 ms, 100% and 50% busy), "Post" once
		var results = GpuCounterResults.Build( Counters,
		[
			("Opaque", 0, [2e6, 200, 1000], 2),
			("Opaque", 1, [6e6, 100, 3000], 2),
			("Post", 0, [10e6, 40, 500], 2),
		], 2 );

		Assert.AreEqual( 2, results.Samples );
		CollectionAssert.AreEqual( new[] { "Post", "Opaque" }, results.Scopes.Select( s => s.Name ).ToArray(), "longest first" );
		var opaque = results.Scopes[1];
		Assert.AreEqual( 2, opaque.Occurrences );
		Assert.AreEqual( 4e6, opaque.Values[0], 1e-6, "times add up" );
		Assert.AreEqual( 2000, opaque.Values[2], 1e-9, "counts add up" );
		Assert.AreEqual( (100 * 1 + 50 * 3) / 4.0, opaque.Values[1], 1e-9, "percentages weighted by GPU time" );
		Assert.AreEqual( 20, results.Value( "Post", "PSBusy" ), 1e-9 );
		Assert.IsTrue( double.IsNaN( results.Value( "Post", "L2CacheHit" ) ) );
	}

	[TestMethod]
	public void TheTableAndCsvShowEveryScope()
	{
		var results = GpuCounterResults.Build( Counters, [("Opaque", 0, [2e6, 50, 1500], 1), ("Post \"x\"", 0, [1e6, 20, 0], 1)], 1 );
		var csv = results.ToCsv().Split( '\n', StringSplitOptions.RemoveEmptyEntries );
		Assert.AreEqual( "scope,occurrences,GPUTime (ns),PSBusy (%),PSPixelsOut (count)", csv[0].TrimEnd( '\r' ) );
		Assert.AreEqual( "\"Opaque\",1,2000000,50,1500", csv[1].TrimEnd( '\r' ) );
		Assert.AreEqual( "\"Post \"\"x\"\"\",1,1000000,20,0", csv[2].TrimEnd( '\r' ) );

		var table = results.ToTable();
		StringAssert.Contains( table, "GPUTime ms" );
		StringAssert.Contains( table, "2.000" );
		StringAssert.Contains( table, "1500" );
	}

	/// <summary>
	/// On an AMD GPU with GPUPerfAPI to hand (RenderDoc's copy, or BOREALIS_GPA_PATH): two scopes on a device of its own,
	/// sampled over the frames GPA needs, each come back with GPU time; the clear writes, the fill doesn't shade pixels.
	/// </summary>
	[TestMethod]
	public void ScopesAreSampledOverFrames()
	{
		if ( Device.Adapter.VendorId != 0x1002 ) Assert.Inconclusive( "GPU counters are AMD's" );
		if ( GpuCountersAvailable() is { } why ) Assert.Inconclusive( why );

		var notes = new List<string>();
		using var device = Borealis.Vulkan.Device.Create( new DeviceOptions
		{
			ApplicationName = "Borealis.Vulkan.Test counters",
			Presentation = false,
			GpuCounters = "GPUTime,CSBusy,PSPixelsOut,WriteSize",
			Message = m =>
			{
				lock ( notes ) notes.Add( $"{m.Severity} {m.Id}: {m.Text}" );
			},
		} );

		var counters = device.Counters;
		if ( counters is null )
		{
			// Inconclusive only for GPA's own answer that it doesn't support this GPU (GCN 4, the RX 580), when the context
			// opens; any other failure fails
			string[] seen;
			lock ( notes ) seen = notes.ToArray();
			if ( seen.Any( IsHardwareNotSupported ) ) Assert.Inconclusive( "GPUPerfAPI doesn't support this GPU" );
			Assert.Fail( "GPU counters didn't open:\n" + string.Join( "\n", seen ) );
		}

		Assert.IsTrue( counters.PassCount >= 1 );
		Assert.AreEqual( "GPUTime", counters.Counters[0].Name );

		var texture = device.CreateTexture( TextureInfo.RenderTarget( 2048, 2048, Format.RGBA16Float ) );
		var buffer = device.CreateBuffer( new BufferInfo { Size = 64 << 20, Usage = BufferUsage.Storage } );
		using var timer = new PassTimer( device );
		counters.Capture( 2 );
		var layout = ImageLayout.Undefined;
		for ( long frame = 1; frame < 200 && counters.Capturing; frame++ )
		{
			device.BeginFrame();
			timer.BeginFrame( frame );
			var list = device.BeginCommandList( QueueType.Graphics, "Counted" );
			timer.ResetIn( list );
			list.Barrier( TextureBarrier.Transition( texture, layout, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			layout = ImageLayout.CopyDestination;

			var clear = timer.Begin( list, "Clear", PassTimer.ScopeKind.Pass );
			list.ClearTexture( texture, Vector4.One );
			timer.End( list, clear );

			var fill = timer.Begin( list, "Fill", PassTimer.ScopeKind.Own );
			list.FillBuffer( buffer, (uint)frame );
			timer.End( list, fill );

			device.Submit( list );
			device.WaitIdle();
		}

		Assert.IsFalse( counters.Capturing, $"the capture finished: {counters.Sessions}; {string.Join( "\n", notes )}" );
		var results = counters.Results;
		Assert.AreEqual( 2, results.Samples, string.Join( "\n", notes ) );
		Assert.IsTrue( results.Value( "Clear", "GPUTime" ) > 0 );
		Assert.IsTrue( results.Value( "Fill", "GPUTime" ) > 0 );
		Assert.AreEqual( 0, results.Value( "Fill", "PSPixelsOut" ), "a fill shades no pixels" );
		device.Destroy( texture );
		device.Destroy( buffer );
	}

	/// <summary>GPA's hardware-unsupported result from opening its context, as <see cref="GpuCounters"/> reports it.</summary>
	static bool IsHardwareNotSupported( string note ) =>
		note.StartsWith( "Warning Borealis.Vulkan.Counters: GpaOpenContext failed: ", StringComparison.Ordinal )
		&& note.Contains( "Hardware Not Supported", StringComparison.OrdinalIgnoreCase );

	[TestMethod]
	public void OnlyTheOpenContextHardwareResultIsUnsupported()
	{
		Assert.IsTrue( IsHardwareNotSupported( "Warning Borealis.Vulkan.Counters: GpaOpenContext failed: GPA Error: Hardware Not Supported. (-24)" ) );
		Assert.IsFalse( IsHardwareNotSupported( "Warning Borealis.Vulkan.Counters: GpaCreateSession failed: GPA Error: Hardware Not Supported. (-24)" ) );
		Assert.IsFalse( IsHardwareNotSupported( "Warning Borealis.Vulkan.Counters: GpaOpenContext failed: GPA Error: Context Not Open. (-2)" ) );
		Assert.IsFalse( IsHardwareNotSupported( "Info Borealis.Vulkan: Hardware Not Supported by something else" ) );
	}

	/// <summary>Each hardware limit is known or unknown on its own: an older GPUPerfAPI lacks the calls, and a call can fail.</summary>
	[TestMethod]
	public void EachHardwareLimitIsKnownOrUnknownOnItsOwn()
	{
		Assert.AreEqual( "40 wave slots, 1536 VGPRs, 64 KiB LDS", GpuCounters.DescribeLimits( 40, 1536, 64 << 10 ) );
		Assert.AreEqual( "limits unknown to this GPUPerfAPI", GpuCounters.DescribeLimits( 0, 0, 0 ) );
		Assert.AreEqual( "40 wave slots, VGPRs unknown, 64 KiB LDS", GpuCounters.DescribeLimits( 40, 0, 64 << 10 ) );
		Assert.AreEqual( "wave slots unknown, 1536 VGPRs, 64 KiB LDS", GpuCounters.DescribeLimits( 0, 1536, 64 << 10 ) );
		Assert.AreEqual( "40 wave slots, 1536 VGPRs, LDS unknown", GpuCounters.DescribeLimits( 40, 1536, 0 ) );
	}

	/// <summary>
	/// A library that isn't GPUPerfAPI 4.x is turned away before anything is bound, and a failed start gives back its claim:
	/// the next try gets the same answer, not "already in use".
	/// </summary>
	[TestMethod]
	public void AnIncompatibleLibraryIsRejectedAndTheClaimIsGivenBack()
	{
		var other = OperatingSystem.IsWindows() ? "kernel32.dll" : "libc.so.6";
		Assert.IsTrue( System.Runtime.InteropServices.NativeLibrary.TryLoad( other, out var handle ), other );
		try
		{
			StringAssert.Contains( Gpa.Check( name => System.Runtime.InteropServices.NativeLibrary.TryGetExport( handle, name, out var address ) ? address : 0 ), "GpaGetVersion" );
		}
		finally
		{
			System.Runtime.InteropServices.NativeLibrary.Free( handle );
		}

		var first = GpuCounters.Prepare();
		if ( first is null )
		{
			GpuCounters.Release();
			Assert.Inconclusive( "GPUPerfAPI started here, so there's no failure to retry" );
		}

		Assert.AreEqual( first, GpuCounters.Prepare(), "a failed start released its claim" );
	}

	/// <summary>
	/// GPUPerfAPI copies by their exports, without one on the machine: a 4.2 copy without the LDS call (it came in 4.3) is
	/// taken, with its LDS limit unknown and the other two read; a 4.x copy missing a required call, or a 3.x one, is
	/// turned away and released, and the valid copy after it taken; a limit call that fails reads unknown, on its own.
	/// </summary>
	[TestMethod]
	public unsafe void OlderGpuPerfApiCopiesAreTakenOrTurnedAwayByTheirExports()
	{
		var released = new List<string>();
		Gpa.Candidate Copy( string name, delegate* unmanaged[Cdecl]< uint*, uint*, uint*, uint*, int > version, params string[] without )
		{
			var exports = new Dictionary<string, nint> { ["GpaGetVersion"] = (nint)version };
			foreach ( var required in Gpa.RequiredExports ) exports[required] = (nint)(delegate* unmanaged[Cdecl]< int >)&FakeGpa.Nothing;
			exports["GpaGetDeviceMaxWaveSlots"] = (nint)(delegate* unmanaged[Cdecl]< nint, uint*, int >)&FakeGpa.WaveSlots;
			exports["GpaGetDeviceMaxVgprs"] = (nint)(delegate* unmanaged[Cdecl]< nint, uint*, int >)&FakeGpa.Vgprs;
			exports["GpaGetDeviceMaxLdsBytes"] = (nint)(delegate* unmanaged[Cdecl]< nint, uint*, int >)&FakeGpa.Fails;
			foreach ( var gone in without ) exports.Remove( gone );
			return new Gpa.Candidate( name, 0, export => exports.GetValueOrDefault( export ), () => released.Add( name ) );
		}

		// 4.2: no LDS call, taken
		var v42 = Copy( "4.2", &FakeGpa.Version42, "GpaGetDeviceMaxLdsBytes" );
		var (chosen, rejected) = Gpa.Choose( [v42] );
		Assert.AreEqual( "4.2", chosen?.Name, rejected );
		Assert.IsNull( rejected );
		Assert.AreEqual( 0, chosen.Value.Export( "GpaGetDeviceMaxLdsBytes" ), "the 4.2 copy has no LDS call" );
		var context = (nint)1;
		var limits = (Gpa.Limit( (delegate* unmanaged[Cdecl]< nint, uint*, int >)chosen.Value.Export( "GpaGetDeviceMaxWaveSlots" ), context ),
			Gpa.Limit( (delegate* unmanaged[Cdecl]< nint, uint*, int >)chosen.Value.Export( "GpaGetDeviceMaxVgprs" ), context ),
			Gpa.Limit( (delegate* unmanaged[Cdecl]< nint, uint*, int >)chosen.Value.Export( "GpaGetDeviceMaxLdsBytes" ), context ));
		Assert.AreEqual( (40, 1536, 0), limits );
		Assert.AreEqual( "40 wave slots, 1536 VGPRs, LDS unknown", GpuCounters.DescribeLimits( limits.Item1, limits.Item2, limits.Item3 ) );

		// A call that's there but fails reads unknown too, the others still read
		Assert.AreEqual( 0, Gpa.Limit( &FakeGpa.Fails, context ) );

		// Missing a required call, then 3.x: each turned away and released, the valid copy after them taken
		var missing = Copy( "missing", &FakeGpa.Version42, "GpaCreateSession" );
		var old = Copy( "3.x", &FakeGpa.Version31 );
		var good = Copy( "4.4", &FakeGpa.Version44 );
		(chosen, rejected) = Gpa.Choose( [missing, old, good] );
		Assert.AreEqual( "4.4", chosen?.Name );
		CollectionAssert.AreEqual( new[] { "missing", "3.x" }, released );
		StringAssert.Contains( rejected, "missing: GPUPerfAPI 4.2.0.0 lacks GpaCreateSession" );

		// Nothing usable: none taken, every one released, the first reason given
		released.Clear();
		(chosen, rejected) = Gpa.Choose( [Copy( "3.x", &FakeGpa.Version31 ), Copy( "no version", &FakeGpa.Version44, "GpaGetVersion" )] );
		Assert.IsNull( chosen );
		Assert.AreEqual( 2, released.Count );
		StringAssert.Contains( rejected, "isn't the supported 4.x" );
	}

	// Entry points standing in for a GPUPerfAPI copy's
	static unsafe class FakeGpa
	{
		static int Version( uint* major, uint* minor, uint* build, uint* update, uint a, uint b )
		{
			(*major, *minor, *build, *update) = (a, b, 0u, 0u);
			return Gpa.Ok;
		}

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Version31( uint* major, uint* minor, uint* build, uint* update ) => Version( major, minor, build, update, 3, 1 );

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Version42( uint* major, uint* minor, uint* build, uint* update ) => Version( major, minor, build, update, 4, 2 );

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Version44( uint* major, uint* minor, uint* build, uint* update ) => Version( major, minor, build, update, 4, 4 );

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Nothing() => Gpa.Ok;

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int WaveSlots( nint context, uint* value )
		{
			*value = 40;
			return Gpa.Ok;
		}

		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Vgprs( nint context, uint* value )
		{
			*value = 1536;
			return Gpa.Ok;
		}

		// As a failing call: writes a value the caller mustn't take
		[System.Runtime.InteropServices.UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
		public static int Fails( nint context, uint* value )
		{
			*value = 12345;
			return -1;
		}
	}

	static string GpuCountersAvailable() => Gpa.Candidates().Any( System.IO.File.Exists ) ? null : "GPUPerfAPIVK-x64.dll isn't here";
}
