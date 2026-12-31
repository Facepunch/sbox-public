using System;
using System.IO;

namespace Sandbox.Test.Tools.InteropGen;

/// <summary>
/// Tests for processing a manifest of interop definitions.
/// </summary>
[TestClass]
public class ManifestTests
{
	private string _folder;

	[TestInitialize]
	public void CreateFolder()
	{
		_folder = Directory.CreateTempSubdirectory( "interopgen" ).FullName;
	}

	[TestCleanup]
	public void DeleteFolder()
	{
		Directory.Delete( _folder, true );
	}

	private void WriteDefinition( string name )
	{
		File.WriteAllText( Path.Combine( _folder, $"{name}.def" ), $"""
			ident "{name}"
			nativedll {name}.dll
			exceptions "Sandbox.Interop.BindingException"
			namespace "Managed.{name}"
			cpp "interop.{name}.cpp"
			hpp "interop.{name}.h"
			cs "Interop.{name}.cs"
			""" );
	}

	private bool Exists( string file ) => File.Exists( Path.Combine( _folder, file ) );

	/// <summary>
	/// Bindings for a definition that has left the manifest are deleted, and other files are left alone.
	/// </summary>
	[TestMethod]
	public void RemovesBindingsOfUnlistedDefinitions()
	{
		WriteDefinition( "Kept" );
		File.WriteAllText( Path.Combine( _folder, "manifest.def" ), "Kept.def" );
		File.WriteAllText( Path.Combine( _folder, "Interop.Removed.cs" ), "" );
		File.WriteAllText( Path.Combine( _folder, "Other.cs" ), "" );

		// A project whose last definition is gone
		Directory.CreateDirectory( Path.Combine( _folder, "Project" ) );
		File.WriteAllText( Path.Combine( _folder, "Project", "Project.csproj" ), "" );
		File.WriteAllText( Path.Combine( _folder, "Project", "Interop.Removed.cs" ), "" );
		Directory.CreateDirectory( Path.Combine( _folder, "Folder" ) );
		File.WriteAllText( Path.Combine( _folder, "Folder", "Interop.Other.cs" ), "" );

		Assert.IsTrue( Facepunch.InteropGen.Program.ProcessManifest( _folder, skipNative: true ) );

		Assert.IsTrue( Exists( "Interop.Kept.cs" ) );
		Assert.IsFalse( Exists( "Interop.Removed.cs" ) );
		Assert.IsFalse( Exists( "Project/Interop.Removed.cs" ) );
		Assert.IsTrue( Exists( "Folder/Interop.Other.cs" ) );
		Assert.IsTrue( Exists( "Other.cs" ) );
	}

	/// <summary>
	/// A failed run doesn't know every output, so it deletes nothing.
	/// </summary>
	[TestMethod]
	public void KeepsBindingsWhenADefinitionFails()
	{
		WriteDefinition( "Kept" );
		File.WriteAllText( Path.Combine( _folder, "manifest.def" ), "Kept.def\nMissing.def" );
		File.WriteAllText( Path.Combine( _folder, "Interop.Missing.cs" ), "" );

		Assert.IsFalse( Facepunch.InteropGen.Program.ProcessManifest( _folder, skipNative: true ) );

		Assert.IsTrue( Exists( "Interop.Missing.cs" ) );
	}
}
