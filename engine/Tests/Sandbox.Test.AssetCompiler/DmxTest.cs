using System.Text;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class DmxTest
{
	[TestMethod]
	public void ReadsText()
	{
		var file = DmxFile.Read( Encoding.UTF8.GetBytes( """
			<!-- dmx encoding keyvalues2 4 format model 22 -->
			"DmElement"
			{
				"id" "elementid" "4cdae220-77fc-074c-a2e1-5ee33023bac0"
				"name" "string" "root"
				"model" "element" "f8eb821e-4796-1947-8916-da84185fefdf"
				"path" "string" "c:\\art\models\"x\""
				"points" "vector3_array"
				[
					"1 2 3",
					"4 5 6"
				]
				"none" "float_array" [ ]
				"children" "element_array"
				[
					"DmeModel"
					{
						"id" "elementid" "f8eb821e-4796-1947-8916-da84185fefdf"
						"name" "string" "model"
						"visible" "bool" "1"
					},
					"element" "4cdae220-77fc-074c-a2e1-5ee33023bac0"
				]
			}
			""" ) );

		Assert.AreEqual( ("keyvalues2", "model", 22), (file.Encoding, file.Format, file.FormatVersion) );
		Assert.AreEqual( "root", file.Root.Name );
		Assert.AreEqual( "c:\\art\\models\"x\"", file.Root.Get<string>( "path" ) );
		CollectionAssert.AreEqual( new[] { new Vector3( 1, 2, 3 ), new Vector3( 4, 5, 6 ) }, file.Root.Array<Vector3>( "points" ) );
		Assert.AreEqual( 0, ((float[])file.Root["none"]).Length );
		var children = file.Root.Array<DmxElement>( "children" );
		Assert.AreSame( file.Root.Element( "model" ), children[0] );
		Assert.AreSame( file.Root, children[1] );
		Assert.IsTrue( children[0].Get<bool>( "visible" ) );
	}

	[TestMethod]
	public void ReadsBinary()
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream, Encoding.UTF8 );
		void Text( string text ) => writer.Write( Encoding.UTF8.GetBytes( text + "\0" ) );
		Text( "<!-- dmx encoding binary 9 format model 22 -->\n" );
		writer.Write( 0 );
		string[] names = ["DmElement", "root", "points", "child", "label", "hello", "tags"];
		writer.Write( names.Length );
		foreach ( var name in names ) Text( name );
		writer.Write( 2 );
		for ( var i = 0; i < 2; i++ )
		{
			writer.Write( 0 );
			writer.Write( i == 0 ? 1 : -1 );
			writer.Write( Guid.NewGuid().ToByteArray() );
		}
		writer.Write( 4 );
		writer.Write( 2 ); writer.Write( (byte)0x2A ); writer.Write( 1 ); writer.Write( 1f ); writer.Write( 2f ); writer.Write( 3f );
		writer.Write( 3 ); writer.Write( (byte)1 ); writer.Write( 1 );
		writer.Write( 4 ); writer.Write( (byte)5 ); writer.Write( 5 );
		writer.Write( 6 ); writer.Write( (byte)0x25 ); writer.Write( 2 ); Text( "a" ); Text( "b" );
		writer.Write( 0 );
		var data = stream.ToArray();

		var root = DmxFile.Read( data ).Root;
		Assert.AreEqual( "root", root.Name );
		CollectionAssert.AreEqual( new[] { new Vector3( 1, 2, 3 ) }, root.Array<Vector3>( "points" ) );
		Assert.AreEqual( "", root.Element( "child" ).Name );
		Assert.AreEqual( "hello", root.Get<string>( "label" ) );
		CollectionAssert.AreEqual( new[] { "a", "b" }, root.Array<string>( "tags" ) );

		// Cut short anywhere, it says so rather than read what isn't there
		for ( var length = 0; length < data.Length; length++ )
			Assert.ThrowsException<InvalidDataException>( () => DmxFile.Read( data[..length] ) );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	[DataRow( 4 )]
	public void ReadsTheShortestAttributes( int version )
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream, Encoding.UTF8 );
		void Text( string text ) => writer.Write( Encoding.UTF8.GetBytes( text + "\0" ) );
		void Name( int symbol )
		{
			if ( version == 1 ) Text( symbol == 0 ? "DmElement" : "on" );
			else writer.Write( (ushort)symbol );
		}

		Text( $"<!-- dmx encoding binary {version} format model 1 -->\n" );
		if ( version >= 4 ) writer.Write( 2 );
		else if ( version >= 2 ) writer.Write( (ushort)2 );
		if ( version >= 2 ) Text( "DmElement" );
		if ( version >= 2 ) Text( "on" );
		writer.Write( 1 );
		Name( 0 );
		if ( version >= 4 ) Name( 1 );
		else Text( "on" );
		writer.Write( Guid.NewGuid().ToByteArray() );
		writer.Write( 1 );
		Name( 1 ); writer.Write( (byte)4 ); writer.Write( true );

		Assert.IsTrue( DmxFile.Read( stream.ToArray() ).Root.Get<bool>( "on" ) );
	}

	[TestMethod]
	[DataRow( "\"DmElement\" { \"a\" ", "\"DmElement\" { \"a\" " )]
	[DataRow( "\"DmElement\" { ", "\"a\" \"element_array\" [ \"DmElement\" { " )]
	public void TextCanOnlyNestSoDeep( string start, string more ) =>
		Assert.ThrowsException<InvalidDataException>( () => DmxFile.Read( Encoding.UTF8.GetBytes( "<!-- dmx encoding keyvalues2 4 format model 22 -->\n" + start + string.Concat( Enumerable.Repeat( more, 100_000 ) ) ) ) );
}
