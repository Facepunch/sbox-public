using Facepunch.Steps;

namespace BuildTests;

/// <summary>
/// <see cref="PublicArtifactManifestCheck"/>: verifies a public artifact manifest contains the host platform's
/// core native engine binary before restoring artifacts.
/// </summary>
[TestClass]
public class PublicArtifactManifestCheckTest
{
	[TestMethod]
	[DataRow( "win64", "game/bin/win64/engine2.dll" )]
	[DataRow( "linuxsteamrt64", "game/bin/linuxsteamrt64/libengine2.so" )]
	[DataRow( "osxarm64", "game/bin/osxarm64/libengine2.dylib" )]
	[DataRow( "WIN64", "game/bin/win64/engine2.dll" )]
	[DataRow( "OsxArm64", "game/bin/osxarm64/libengine2.dylib" )]
	public void ExpectedEngineBinaryPathMatchesKnownPlatforms( string platform, string expected )
	{
		Assert.AreEqual( expected, PublicArtifactManifestCheck.ExpectedEngineBinaryPath( platform ) );
	}

	[TestMethod]
	[DataRow( null )]
	[DataRow( "" )]
	[DataRow( "   " )]
	[DataRow( "unknown64" )]
	public void ExpectedEngineBinaryPathReturnsNullForUnknownPlatform( string platform )
	{
		Assert.IsNull( PublicArtifactManifestCheck.ExpectedEngineBinaryPath( platform ) );
	}

	[TestMethod]
	[DataRow( "win64", "game/bin/win64/engine2.dll" )]
	[DataRow( "win64", @"game\bin\win64\Engine2.DLL" )]
	[DataRow( "linuxsteamrt64", "game/bin/linuxsteamrt64/libengine2.so" )]
	[DataRow( "osxarm64", "game/bin/osxarm64/libengine2.dylib" )]
	public void CompleteManifestPassesForHostPlatform( string platform, string engineBinaryPath )
	{
		string[] files =
		[
			"game/bin/osxarm64/libHarfBuzzSharp.dylib",
			"game/core/shaders/error.shader_c",
			engineBinaryPath
		];

		var ok = PublicArtifactManifestCheck.HasPlatformEngineBinary( files, platform, shadersOnly: false, out var missing );

		Assert.IsTrue( ok );
		Assert.IsNull( missing );
	}

	[TestMethod]
	public void IncompleteMacOsManifestIsRejectedWhileWindowsAndLinuxPass()
	{
		// Mirrors an incomplete manifest that contains Windows and Linux engine2 binaries
		// plus only the four supporting macOS third-party libraries (omitting libengine2.dylib).
		string[] files =
		[
			"game/bin/win64/engine2.dll",
			"game/bin/linuxsteamrt64/libengine2.so",
			"game/bin/osxarm64/libHarfBuzzSharp.dylib",
			"game/bin/osxarm64/libSkiaSharp.dylib",
			"game/bin/osxarm64/libsteam_api.dylib",
			"game/bin/osxarm64/libvulkan_kosmickrisp.dylib"
		];

		Assert.IsTrue( PublicArtifactManifestCheck.HasPlatformEngineBinary( files, "win64", shadersOnly: false, out var winMissing ) );
		Assert.IsNull( winMissing );

		Assert.IsTrue( PublicArtifactManifestCheck.HasPlatformEngineBinary( files, "linuxsteamrt64", shadersOnly: false, out var linuxMissing ) );
		Assert.IsNull( linuxMissing );

		Assert.IsFalse( PublicArtifactManifestCheck.HasPlatformEngineBinary( files, "osxarm64", shadersOnly: false, out var osxMissing ) );
		Assert.AreEqual( "game/bin/osxarm64/libengine2.dylib", osxMissing );
	}

	[TestMethod]
	[DataRow( "win64", "game/bin/win64/engine2.dll" )]
	[DataRow( "linuxsteamrt64", "game/bin/linuxsteamrt64/libengine2.so" )]
	[DataRow( "osxarm64", "game/bin/osxarm64/libengine2.dylib" )]
	public void MissingEngineBinaryIsDetectedForEachPlatform( string platform, string expectedMissing )
	{
		string[] files =
		[
			null,
			"",
			"game/core/shaders/error.shader_c",
			"game/bin/win64/tier0.dll",
			"game/bin/linuxsteamrt64/libtier0.so",
			"game/bin/osxarm64/libsteam_api.dylib"
		];

		var ok = PublicArtifactManifestCheck.HasPlatformEngineBinary( files, platform, shadersOnly: false, out var missing );

		Assert.IsFalse( ok );
		Assert.AreEqual( expectedMissing, missing );
	}

	[TestMethod]
	[DataRow( "win64", "game/bin/win64/engine2.dll" )]
	[DataRow( "linuxsteamrt64", "game/bin/linuxsteamrt64/libengine2.so" )]
	[DataRow( "osxarm64", "game/bin/osxarm64/libengine2.dylib" )]
	public void NullOrEmptyManifestFailsWhenNativeBinariesRequired( string platform, string expectedMissing )
	{
		Assert.IsFalse( PublicArtifactManifestCheck.HasPlatformEngineBinary( null, platform, shadersOnly: false, out var nullMissing ) );
		Assert.AreEqual( expectedMissing, nullMissing );

		Assert.IsFalse( PublicArtifactManifestCheck.HasPlatformEngineBinary( [], platform, shadersOnly: false, out var emptyMissing ) );
		Assert.AreEqual( expectedMissing, emptyMissing );
	}

	[TestMethod]
	[DataRow( "win64" )]
	[DataRow( "linuxsteamrt64" )]
	[DataRow( "osxarm64" )]
	public void ShadersOnlyBypassesPlatformEngineBinaryCheck( string platform )
	{
		string[] shaderOnlyFiles = ["game/core/shaders/error.shader_c"];

		Assert.IsTrue( PublicArtifactManifestCheck.HasPlatformEngineBinary( shaderOnlyFiles, platform, shadersOnly: true, out var missing ) );
		Assert.IsNull( missing );

		Assert.IsTrue( PublicArtifactManifestCheck.HasPlatformEngineBinary( [], platform, shadersOnly: true, out var emptyMissing ) );
		Assert.IsNull( emptyMissing );
	}
}
