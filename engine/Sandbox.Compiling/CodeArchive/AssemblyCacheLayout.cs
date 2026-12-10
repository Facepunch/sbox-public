using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Sandbox;

/// <summary>
/// Shared paths and filename format for the engine and the release build.
/// </summary>
internal static class AssemblyCacheLayout
{
	internal const string ShippedDirectory = "bin/precompile";
	internal const string LocalDirectory = ".source2/precompile";
	internal static readonly IReadOnlyList<string> BundledProjects = ["addons/menu/.sbproj", "addons/sandbox/sandbox.sbproj", "addons/benchmark/benchmark.sbproj"];

	// Use the package short name for display. The hash still includes its full assembly name.
	const string ShortName = @"(?!(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z))[a-z0-9_-]{1,64}";
	static readonly Regex safeName = new( @"\A" + ShortName + @"\z", RegexOptions.CultureInvariant );
	internal static readonly Regex EntryName = new( @"\A" + ShortName + @"\.[0-9a-f]{32}\.dll\z", RegexOptions.CultureInvariant );

	internal static string GetShortName( string assemblyName )
	{
		var name = assemblyName[(assemblyName.LastIndexOf( '.' ) + 1)..].ToLowerInvariant();
		return safeName.IsMatch( name ) ? name : "addon";
	}
}
