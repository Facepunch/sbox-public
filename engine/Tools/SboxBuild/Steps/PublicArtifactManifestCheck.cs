using System;
using System.Collections.Generic;

namespace Facepunch.Steps;

/// <summary>
/// Checks whether a public artifact manifest contains the host platform's core native engine binary.
/// Kept free of SboxBuild state so it can be unit-tested on its own.
/// </summary>
internal static class PublicArtifactManifestCheck
{
	/// <summary>
	/// Expected repository-relative path of the core native engine library for <paramref name="platformDirectory"/>
	/// (for example <c>win64</c>, <c>linuxsteamrt64</c>, or <c>osxarm64</c>), or null if unrecognized.
	/// </summary>
	internal static string ExpectedEngineBinaryPath( string platformDirectory )
	{
		if ( string.IsNullOrWhiteSpace( platformDirectory ) )
			return null;

		var normalized = platformDirectory.ToLowerInvariant();
		var fileName = normalized switch
		{
			"win64" => "engine2.dll",
			"linuxsteamrt64" => "libengine2.so",
			"osxarm64" => "libengine2.dylib",
			_ => null
		};

		return fileName is null ? null : $"game/bin/{normalized}/{fileName}";
	}

	/// <summary>
	/// Returns true when <paramref name="artifactPaths"/> contains the required native engine library for
	/// <paramref name="platformDirectory"/>, or when <paramref name="shadersOnly"/> is set.
	/// Otherwise returns false and sets <paramref name="missingBinaryPath"/> to the expected path.
	/// </summary>
	internal static bool HasPlatformEngineBinary( IEnumerable<string> artifactPaths, string platformDirectory, bool shadersOnly, out string missingBinaryPath )
	{
		missingBinaryPath = null;
		if ( shadersOnly )
			return true;

		var expected = ExpectedEngineBinaryPath( platformDirectory );
		if ( expected is null )
			return true;

		if ( artifactPaths is not null )
		{
			foreach ( var rawPath in artifactPaths )
			{
				if ( string.IsNullOrWhiteSpace( rawPath ) )
					continue;

				var normalized = rawPath.Replace( '\\', '/' );
				if ( string.Equals( normalized, expected, StringComparison.OrdinalIgnoreCase ) )
					return true;
			}
		}

		missingBinaryPath = expected;
		return false;
	}
}
