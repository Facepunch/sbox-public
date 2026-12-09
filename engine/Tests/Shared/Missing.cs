using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// A test that can't run because the machine lacks something. On a developer's machine that's inconclusive; a runner that
/// must have it sets <c>SBOX_TEST_REQUIRE</c> (<c>gpu</c>, <c>content</c>, <c>display</c>, comma separated, or <c>all</c>) and the
/// same test fails, so a broken device or a build without its compiled content can't pass by skipping the suite. Features
/// a device may lack (mesh shaders, async compute, timestamps) stay inconclusive everywhere.
/// </summary>
public static class Missing
{
	/// <summary>The variable a runner sets to make missing devices or content failures.</summary>
	public const string Variable = "SBOX_TEST_REQUIRE";

	/// <summary>Whether this run must have a Vulkan 1.3 device and the validation layer.</summary>
	public static bool GpuRequired => Requires( "gpu" );

	/// <summary>Whether this run must have SDL3 and a display to open windows on.</summary>
	public static bool DisplayRequired => Requires( "display" );

	/// <summary>Whether this run must have the checkout's compiled content and built native libraries.</summary>
	public static bool ContentRequired => Requires( "content" );

	static bool Requires( string what )
	{
		var value = Environment.GetEnvironmentVariable( Variable );
		if ( string.IsNullOrWhiteSpace( value ) ) return false;
		foreach ( var part in value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( part.Equals( what, StringComparison.OrdinalIgnoreCase ) || part.Equals( "all", StringComparison.OrdinalIgnoreCase ) || part == "1" ) return true;
		}

		return false;
	}

	/// <summary>No GPU, device, validation layer or window: inconclusive, or a failure where the run requires a GPU.</summary>
	[DoesNotReturn]
	public static void Gpu( string why ) => throw GpuError( why );

	/// <summary>
	/// No SDL3 or no display to open a window on: inconclusive, or a failure where the run requires a display. Apart from the
	/// GPU, so a runner with a device but no desktop session (Lavapipe in CI) still requires the device.
	/// </summary>
	[DoesNotReturn]
	public static void Display( string why ) => throw (DisplayRequired
		? new AssertFailedException( $"{why} ({Variable} requires a display here)" )
		: new AssertInconclusiveException( why ));

	/// <summary>Compiled content or a native library isn't there: inconclusive, or a failure where the run requires content.</summary>
	[DoesNotReturn]
	public static void Content( string why ) => throw ContentError( why );

	/// <summary>
	/// What's tested only exists on Windows (a Windows executable, a Windows-only tool): inconclusive anywhere else, whatever
	/// the run requires, since no runner there can have it.
	/// </summary>
	public static void Windows( string why )
	{
		if ( !OperatingSystem.IsWindows() ) throw new AssertInconclusiveException( $"Windows only: {why}" );
	}

	/// <summary><see cref="Gpu"/> as an exception, for throw expressions.</summary>
	public static Exception GpuError( string why ) => GpuRequired
		? new AssertFailedException( $"{why} ({Variable} requires a GPU here)" )
		: new AssertInconclusiveException( why );

	/// <summary><see cref="Content"/> as an exception, for throw expressions.</summary>
	public static Exception ContentError( string why ) => ContentRequired
		? new AssertFailedException( $"{why} ({Variable} requires content here)" )
		: new AssertInconclusiveException( why );
}
