namespace Borealis.Vulkan;

/// <summary>Opt-in device-loss diagnostics for testing crash reports on hardware (<c>-borealisvulkan-forcefault</c>).</summary>
public sealed unsafe partial class Device
{
	/// <summary>
	/// The compute shader, compiled with the repo's DXC (<c>dxc -spirv -fspv-target-env=vulkan1.3 -O3 -HV 2021 -T cs_6_6
	/// -E MainCs</c>) from:
	/// <code>
	/// struct Constants
	/// {
	/// 	uint64_t Address;
	/// };
	///
	/// [[vk::push_constant]] Constants g_Constants;
	///
	/// [numthreads( 64, 1, 1 )]
	/// void MainCs( uint3 id : SV_DispatchThreadID )
	/// {
	/// 	vk::RawBufferStore&lt;uint&gt;( g_Constants.Address + id.x * 4, 0xDEAD0000u + id.x );
	/// }
	/// </code>
	/// </summary>
	static readonly string FaultShader =
		"AwIjBwAGAQAAAA4AIgAAAAAAAAARAAIAAQAAABEAAgALAAAAEQACAOMUAAAOAAMA5BQAAAEAAAAPAAcABQAAAAEAAABNYWluQ3MAAAIAAAADAAAA"
		+ "EAAGAAEAAAARAAAAQAAAAAEAAAABAAAAAwADAAUAAACUAgAABQAJAAQAAAB0eXBlLlB1c2hDb25zdGFudC5Db25zdGFudHMABgAFAAQAAAAAAAAA"
		+ "QWRkcmVzcwAFAAUAAwAAAGdfQ29uc3RhbnRzAAUABAABAAAATWFpbkNzAABHAAQAAgAAAAsAAAAcAAAASAAFAAQAAAAAAAAAIwAAAAAAAABHAAMA"
		+ "BAAAAAIAAAAVAAQABQAAACAAAAABAAAAKwAEAAUAAAAGAAAAAAAAABUABAAHAAAAQAAAAAAAAAArAAUABwAAAAgAAAAAAAEAAAAAACsABQAHAAAA"
		+ "CQAAAAQAAAAAAAAAFQAEAAoAAAAgAAAAAAAAACsABAAKAAAACwAAAAAArd4eAAMABAAAAAcAAAAgAAQADAAAAAkAAAAEAAAAFwAEAA0AAAAKAAAA"
		+ "AwAAACAABAAOAAAAAQAAAA0AAAATAAIADwAAACEAAwAQAAAADwAAACAABAARAAAACQAAAAcAAAAgAAQAEgAAAOUUAAAKAAAAOwAEAAwAAAADAAAA"
		+ "CQAAADsABAAOAAAAAgAAAAEAAAAgAAQAEwAAAAEAAAAKAAAANgAFAA8AAAABAAAAAAAAABAAAAD4AAIAFAAAAEEABQARAAAAFQAAAAMAAAAGAAAA"
		+ "PQAEAAcAAAAWAAAAFQAAAEEABQATAAAAFwAAAAIAAAAGAAAAPQAEAAoAAAAYAAAAFwAAAHEABAAHAAAAGQAAABgAAACEAAUABwAAABoAAAAZAAAA"
		+ "CAAAAIAABQAHAAAAGwAAABYAAAAaAAAAfAAEABIAAAAcAAAAGwAAAD0ABgAKAAAAHQAAABwAAAACAAAABAAAAIAABQAHAAAAHgAAABsAAAAJAAAA"
		+ "gAAFAAoAAAAfAAAAHQAAAAsAAACAAAUACgAAACAAAAAfAAAAGAAAAHwABAASAAAAIQAAAB4AAAA+AAUAIQAAACAAAAACAAAABAAAAP0AAQA4AAEA";

	/// <summary>
	/// Submit a faulting dispatch to the graphics queue and return its sync point. Requires
	/// <see cref="DeviceOptions.BufferAddresses"/>.
	/// The next wait or submission observes the loss if <paramref name="address"/> is unmapped.
	/// </summary>
	public SyncPoint ForceGpuFault( ulong address = 0 )
	{
		if ( !bufferAddresses ) throw new InvalidOperationException( "A forced GPU fault writes through a buffer device address: make the device with BufferAddresses (-borealisvulkan-bufferaddresses)" );
		var shader = CreateShader( Convert.FromBase64String( FaultShader ), "borealis_vulkan_forced_fault.cs" );
		var pipeline = CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs", Name = "borealis_vulkan_forced_fault.cs" } );
		var list = BeginCommandList( QueueType.Graphics, "Forced GPU fault" );
		list.SetPipeline( pipeline );
		if ( address == 0 && ulong.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_FAULT_ADDRESS" ), System.Globalization.NumberStyles.HexNumber, null, out var asked ) ) address = asked;
		list.PushConstants( address == 0 ? 0x1000ul : address );
		list.Marker( "Faulting dispatch" );
		list.Dispatch( 1, 1 );
		return Submit( list );
	}
}
