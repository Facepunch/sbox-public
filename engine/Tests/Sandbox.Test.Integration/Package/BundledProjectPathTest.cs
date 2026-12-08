using System;

namespace PackageTests;

/// <summary>
/// Only installed bundled projects bypass flat assemblies in the retail client.
/// </summary>
[TestClass]
public class BundledProjectPathTest
{
	/// <summary>
	/// A stale DLL cannot override installed source, while standalone and ordinary binary projects keep their flat DLLs.
	/// </summary>
	[TestMethod]
	[DataRow( "addons/menu/.sbproj" )]
	[DataRow( "addons/sandbox/sandbox.sbproj" )]
	[DataRow( "addons/benchmark/benchmark.sbproj" )]
	public void FlatAssemblyEligibility( string relative )
	{
		var path = EngineFileSystem.Root.GetFullPath( relative );
		Assert.IsTrue( Project.IsBundledProjectPath( path ) );
		Assert.AreEqual( OperatingSystem.IsWindows(), Project.IsBundledProjectPath( path.ToUpperInvariant() ) );
		Assert.IsFalse( Project.CanLoadFlatAssemblies( path, standalone: false ) );
		Assert.IsTrue( Project.CanLoadFlatAssemblies( path, standalone: true ) );
		Assert.IsTrue( Project.CanLoadFlatAssemblies( EngineFileSystem.Root.GetFullPath( $"elsewhere/{relative}" ), standalone: false ) );
	}
}
