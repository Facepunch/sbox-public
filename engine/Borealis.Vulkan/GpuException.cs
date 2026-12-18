namespace Borealis.Vulkan;

/// <summary>
/// Thrown when a Vulkan call fails.
/// </summary>
public sealed class GpuException : Exception
{
	/// <summary>The VkResult the call returned, as a number.</summary>
	public int Result { get; }

	/// <summary>Whether it failed because the device is lost (<see cref="Device.IsLost"/>).</summary>
	public bool IsDeviceLost => Result == (int)Bindings.VkResult.ErrorDeviceLost;

	internal GpuException( string call, Bindings.VkResult result ) : base( $"{call} failed: {result}" )
	{
		Result = (int)result;
		var cut = call?.IndexOfAny( ['(', ' '] ) ?? -1;
		Call = cut > 0 ? call[..cut] : call;
	}

	/// <summary>A failure that isn't a Vulkan result.</summary>
	public GpuException( string message ) : base( message )
	{
	}

	/// <summary>
	/// A device's startup that failed for something other than a Vulkan call (<paramref name="inner"/>): at
	/// <paramref name="stage"/>, on <paramref name="adapters"/>.
	/// </summary>
	public GpuException( string message, string stage, IReadOnlyList<GpuAdapterProblem> adapters, Exception inner ) : base( message, inner )
	{
		Stage = stage;
		Adapters = adapters ?? [];
		Call = inner is GpuException failed ? failed.Call : inner?.GetType().Name;
	}

	/// <summary>
	/// The call that failed, for the crash tags: the Vulkan function (<c>vkCreateDevice</c>), or what was asked of it when no
	/// call failed (<c>vkEnumeratePhysicalDevices</c> when no GPU had what's needed); null when not known.
	/// </summary>
	public string Call { get; internal set; }

	/// <summary>
	/// For a device that couldn't be made, how far it got: <c>loader</c> (missing, outdated or unusable Vulkan loader), <c>instance</c>,
	/// <c>adapter</c> (no GPU has what Borealis.Vulkan needs), <c>device</c> (the chosen GPU's device couldn't be made),
	/// <c>setup</c> (the device was made, what it needs next wasn't); null for a failure once it was.
	/// </summary>
	public string Stage { get; internal set; }

	/// <summary>For a device that couldn't be made: each GPU it looked at and what that one lacked (null for the chosen one at <c>device</c>).</summary>
	public IReadOnlyList<GpuAdapterProblem> Adapters { get; internal set; } = [];
}

/// <summary>A GPU a device couldn't be made on, and what it lacked: features, limits or a Vulkan version, or the call that failed.</summary>
public sealed record GpuAdapterProblem( string Name, uint VendorId, uint DeviceId, string DriverVersion, string ApiVersion, string Missing );
