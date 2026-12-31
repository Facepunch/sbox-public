using Editor;
using Sandbox.AssetCompiler;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EditorTests;

[TestClass]
public class AssetDatabaseTests
{
	[TestMethod]
	public void FilesAreInsideTheFoldersAboveThem()
	{
		var gone = new HashSet<string>( ["C:/game/props.old", "C:/game/readme.txt"], StringComparer.OrdinalIgnoreCase );
		Assert.IsTrue( AssetDatabase.IsInsideAny( gone, "C:/game/Props.old/crate.vmdl" ) );
		Assert.IsTrue( AssetDatabase.IsInsideAny( gone, "C:/game/props.old/a/b/crate.vmdl" ) );
		Assert.IsFalse( AssetDatabase.IsInsideAny( gone, "C:/game/props.old.vmdl" ) );
		Assert.IsFalse( AssetDatabase.IsInsideAny( gone, "C:/game/props.older/crate.vmdl" ) );
		Assert.IsFalse( AssetDatabase.IsInsideAny( gone, "C:/game/props.old" ) );
	}

	[TestMethod]
	public void PackedMapsAreCompiledFiles()
	{
		AssetType.ForFile( "maps/a.vpk", out var compiled, out var order );
		Assert.IsTrue( compiled );
		Assert.AreEqual( -1, order, "Before a loose compiled map" );
	}

	[TestMethod]
	public void ReadsWhatAPackedMapUses()
	{
		var folder = Directory.CreateTempSubdirectory( "assetdatabase" ).FullName;
		try
		{
			Directory.CreateDirectory( Path.Combine( folder, "maps" ) );
			File.WriteAllText( Path.Combine( folder, "maps", "a.vmap" ), "models/crate.vmdl\nmaps/a/world.vwrld" );
			var session = new CompileSession( new()
			{
				Mounts = new( [new( "game", folder )] ),
				Compilers = new( [new TestMapCompiler()] )
			} );
			Assert.IsTrue( session.Compile( "maps/a.vmap" ), string.Join( "\n", session.Messages ) );

			var map = Path.Combine( folder, "maps", "a.vpk" );
			File.WriteAllBytes( map, Pack( "maps", "a", "vmap_c", session.Outputs[^1].Data, "maps/a", "world", "vwrld_c", [] ) );
			var info = AssetDatabase.ReadPackedMap( map, "maps/a.vmap" );
			CollectionAssert.AreEqual( new[] { "models/crate.vmdl" }, new List<string>( info.References ), "Without what's in the package" );
			Assert.AreEqual( "maps/a.vmap", info.Info.Inputs[0].Path );

			Assert.IsNull( AssetDatabase.ReadPackedMap( map, "maps/b.vmap" ) );
			File.WriteAllText( map, "not a package" );
			Assert.IsNull( AssetDatabase.ReadPackedMap( map, "maps/a.vmap" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	sealed class TestMapCompiler : TypeCompiler
	{
		public override string Identifier => "CompileTestMap";
		public override string Extension => "vmap";
		public override IReadOnlyList<(string, uint)> Versions => [("Test Map Version", 1)];

		public override void Compile( CompileContext context )
		{
			foreach ( var name in Encoding.UTF8.GetString( context.ReadSource() ).Split( '\n' ) ) context.AddReference( name );
			context.Data.Write( context.ReadSource() );
		}
	}

	/// <summary>
	/// A package of two files, each the only one of its extension.
	/// </summary>
	static byte[] Pack( string folder, string name, string extension, byte[] data, string folder2, string name2, string extension2, byte[] data2 )
	{
		using var tree = new MemoryStream();
		using var entries = new BinaryWriter( tree );
		void Entry( string folder, string name, string extension, int start, int length )
		{
			entries.Write( Encoding.UTF8.GetBytes( $"{extension}\0{folder}\0{name}\0" ) );
			entries.Write( 0u );
			entries.Write( (ushort)0 );
			entries.Write( (ushort)0x7FFF );
			entries.Write( start );
			entries.Write( length );
			entries.Write( (ushort)0xFFFF );
			entries.Write( (ushort)0 );
		}
		Entry( folder, name, extension, 0, data.Length );
		Entry( folder2, name2, extension2, data.Length, data2.Length );
		entries.Write( (byte)0 );

		using var package = new MemoryStream();
		using var writer = new BinaryWriter( package );
		foreach ( var part in new[] { 0x55AA1234u, 2u, (uint)tree.Length, (uint)(data.Length + data2.Length), 0u, 0u, 0u } ) writer.Write( part );
		writer.Write( tree.ToArray() );
		writer.Write( data );
		writer.Write( data2 );
		return package.ToArray();
	}
}
