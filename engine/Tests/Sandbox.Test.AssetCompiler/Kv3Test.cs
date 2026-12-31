using System.Text;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

[TestClass]
public class Kv3Test
{
	const string TextHeader = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n";

	static Dictionary<string, object> RoundTrip( Kv3Value value, bool compress ) =>
		(Dictionary<string, object>)Kv3.Read( Kv3BinaryWriter.Write( value, Kv3Format.Generic, compress ) );

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void KeepsEveryKindOfValue( bool compress )
	{
		var random = new Random( 1 );
		var blob = new byte[70_000];
		for ( var i = 0; i < blob.Length; i++ ) blob[i] = (byte)(random.Next( 4 ) * (i / 5000));

		var read = RoundTrip( new Kv3ObjectValue( [] )
		{
			{ "null", Kv3NullValue.Instance },
			{ "yes", true },
			{ "no", false },
			{ "mixed", new Kv3ArrayValue( [true, false, true] ) },
			{ "zero", 0 },
			{ "one", 1 },
			{ "small", -5 },
			{ "large", long.MinValue },
			{ "unsigned", ulong.MaxValue },
			{ "real", 0.1 },
			{ "realone", 1.0 },
			{ "empty", "" },
			{ "text", "naïve ☃" },
			{ "repeated", "text" },
			{ "none", new Kv3ArrayValue( [] ) },
			{ "ints", new Kv3ArrayValue( [1, 1, 1] ) },
			{ "wide", new Kv3ArrayValue( [1, long.MaxValue] ) },
			{ "anything", new Kv3ArrayValue( [1, "two", new Kv3ObjectValue( [] ) { { "three", 3 } }] ) },
			{ "blob", blob },
			{ "small blob", new byte[] { 1, 2, 3 } },
			{ "no blob", System.Array.Empty<byte>() },
		}, compress );

		Assert.IsNull( read["null"] );
		Assert.AreEqual( true, read["yes"] );
		Assert.AreEqual( false, read["no"] );
		CollectionAssert.AreEqual( new object[] { true, false, true }, (object[])read["mixed"] );
		Assert.AreEqual( 0, Convert.ToInt32( read["zero"] ) );
		Assert.AreEqual( 1, Convert.ToInt32( read["one"] ) );
		Assert.AreEqual( -5, Convert.ToInt32( read["small"] ) );
		Assert.AreEqual( long.MinValue, Convert.ToInt64( read["large"] ) );
		Assert.AreEqual( ulong.MaxValue, Convert.ToUInt64( read["unsigned"] ) );
		Assert.AreEqual( 0.1, read["real"] );
		Assert.AreEqual( 1.0, read["realone"] );
		Assert.AreEqual( "", read["empty"] );
		Assert.AreEqual( "naïve ☃", read["text"] );
		Assert.AreEqual( "text", read["repeated"] );
		Assert.AreEqual( 0, ((object[])read["none"]).Length );
		Assert.AreEqual( 3, ((object[])read["ints"]).Length );
		Assert.AreEqual( long.MaxValue, Convert.ToInt64( ((object[])read["wide"])[1] ) );
		Assert.AreEqual( "two", ((object[])read["anything"])[1] );
		CollectionAssert.AreEqual( blob, (byte[])read["blob"] );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, (byte[])read["small blob"] );
		Assert.AreEqual( 0, ((byte[])read["no blob"]).Length );
	}

	[TestMethod]
	public void CompressesOnlyWhatGetsSmaller()
	{
		var noise = new byte[5000];
		new Random( 2 ).NextBytes( noise );
		var plain = Kv3BinaryWriter.Write( new Kv3ObjectValue( [] ) { { "noise", noise } }, Kv3Format.Generic );
		Assert.IsTrue( plain.Length > noise.Length );
		var packed = Kv3BinaryWriter.Write( new Kv3ObjectValue( [] ) { { "nothing", new byte[5000] } }, Kv3Format.Generic );
		Assert.IsTrue( packed.Length < 400, $"{packed.Length} bytes" );
	}

	[TestMethod]
	public void TextKeepsBlobsAndReferences()
	{
		var text = """
			{
				bytes = #[ 00 FF
					1a ]
				material = resource:"materials/a.vmat"
			}
			""";
		var value = Kv3TextSerializer.ParseValue( text );
		CollectionAssert.AreEqual( new byte[] { 0, 255, 26 }, ((Kv3BlobValue)value.Get( "bytes" )).Value );
		CollectionAssert.AreEqual( new[] { "materials/a.vmat" }, Kv3Format.References( value ).ToArray() );

		var again = Kv3TextSerializer.ParseValue( Kv3TextSerializer.WriteValue( value ) );
		CollectionAssert.AreEqual( new byte[] { 0, 255, 26 }, ((Kv3BlobValue)again.Get( "bytes" )).Value );
		CollectionAssert.AreEqual( new[] { "materials/a.vmat" }, Kv3Format.References( again ).ToArray() );
	}

	[TestMethod]
	public void ResourcesAreNamedInAnyCase() =>
		CollectionAssert.AreEqual( new[] { "a.vmat", "b.vmat" }, Kv3Format.References( Kv3TextSerializer.ParseValue( """{ a = Resource:"a.vmat" b = [ RESOURCE:"b.vmat", other:"c.vmat" ] }""" ) ).ToArray() );

	[TestMethod]
	public void TextCanOnlyNestSoDeep()
	{
		Assert.ThrowsException<Kv3ParseException>( () => Kv3TextSerializer.ParseValue( new string( '[', 100_000 ) ) );
		Assert.ThrowsException<Kv3ParseException>( () => Kv3TextSerializer.ParseValue( string.Concat( Enumerable.Repeat( "{ a = ", 100_000 ) ) ) );

		// As deep as it goes, there's stack enough on any thread for all that's done with it
		Exception failed = null;
		var thread = new Thread( () =>
		{
			try
			{
				var value = Kv3TextSerializer.ParseValue( string.Concat( Enumerable.Repeat( "{ a = ", 509 ) ) + "resource:\"A.vmat\"" + new string( '}', 509 ) );
				value = GenericDataCompiler.FixReferences( value );
				Assert.AreEqual( "a.vmat", Kv3Format.References( value ).Single() );
				Kv3BinaryWriter.Write( value, Kv3Format.Generic );
				Kv3TextSerializer.WriteValue( value );
			}
			catch ( Exception e ) { failed = e; }
		}, 512 * 1024 );
		thread.Start();
		thread.Join();
		Assert.IsNull( failed, $"{failed}" );
	}

	/// <summary>The same data in every binary encoding, by its name.</summary>
	static IEnumerable<(string Name, byte[] File)> Binaries( Kv3Value value )
	{
		yield return ("2", Kv3BinaryWriter.Write( value, Kv3Format.Generic, false ));
		yield return ("2 packed", Kv3BinaryWriter.Write( value, Kv3Format.Generic ));

		var inOrder = Store( false, out _ );
		foreach ( var (name, encoding, data) in new[]
		{
			("0", "1b860500-f7d8-40c1-ad82-75a48267e714", inOrder),
			("0 in blocks", "95791a46-95bc-4f6c-a70b-05bca1b7dfd2", Blocks( inOrder )),
			("0 in raw blocks", "95791a46-95bc-4f6c-a70b-05bca1b7dfd2", [.. BitConverter.GetBytes( inOrder.Length | int.MinValue ), .. inOrder]),
			("0 packed", "6847348a-63a1-4f5c-a197-53806fd9b119", [.. BitConverter.GetBytes( inOrder.Length ), .. Literals( inOrder )]),
		} ) yield return (name, [.. BitConverter.GetBytes( 0x03564B56 ), .. new Guid( encoding ).ToByteArray(), .. Kv3Format.Generic.ToByteArray(), .. data]);

		var sorted = Store( true, out var counts );
		foreach ( var packed in new[] { false, true } )
			yield return (packed ? "1 packed" : "1", [.. BitConverter.GetBytes( 0x4B563301 ), .. Kv3Format.Generic.ToByteArray(), .. BitConverter.GetBytes( packed ? 1 : 0 ),
				.. counts.Append( sorted.Length ).SelectMany( BitConverter.GetBytes ), .. packed ? Literals( sorted ) : sorted]);

		byte[] Store( bool sort, out int[] counts )
		{
			var parts = new MemoryStream[4];
			for ( var i = 0; i < 4; i++ ) parts[i] = i == 0 || sort ? new() : parts[0];
			var (ones, fours, eights, control) = (parts[0], parts[1], parts[2], parts[3]);
			var strings = new List<string>();
			Collect( value );
			fours.Write( BitConverter.GetBytes( strings.Count ) );
			foreach ( var text in strings ) control.Write( Encoding.UTF8.GetBytes( text + "\0" ) );
			Add( value );
			counts = [(int)ones.Length, (int)fours.Length / 4, (int)eights.Length / 8];
			if ( !sort ) return [.. ones.ToArray(), 255, 255, 255, 255];

			var all = new MemoryStream();
			foreach ( var (part, size) in new[] { (ones, 1), (fours, 4), (eights, 8), (control, 1) } )
			{
				while ( all.Length % size != 0 ) all.WriteByte( 0 );
				all.Write( part.ToArray() );
			}
			return all.ToArray();

			int Index( string text )
			{
				if ( !strings.Contains( text ) ) strings.Add( text );
				return strings.IndexOf( text );
			}

			void Collect( Kv3Value value )
			{
				if ( value.Untyped() is Kv3StringValue text ) Index( text.Value );
				foreach ( var item in value.Items() ) Collect( item );
				if ( value.Untyped() is Kv3ObjectValue data ) foreach ( var member in data.Members ) { Index( member.Name ); Collect( member.Value ); }
			}

			void Add( Kv3Value value )
			{
				var flags = value is Kv3TypedValue ? 0x80 : 0;
				void Type( int type )
				{
					control.WriteByte( (byte)(type | flags) );
					if ( flags != 0 ) control.WriteByte( 1 );
				}

				switch ( value.Untyped() )
				{
					case Kv3BooleanValue flag: Type( 2 ); ones.WriteByte( flag.Value ? (byte)1 : (byte)0 ); break;
					case Kv3IntValue number: Type( 3 ); eights.Write( BitConverter.GetBytes( number.Value ) ); break;
					case Kv3DoubleValue number: Type( 5 ); eights.Write( BitConverter.GetBytes( number.Value ) ); break;
					case Kv3StringValue text: Type( 6 ); fours.Write( BitConverter.GetBytes( Index( text.Value ) ) ); break;
					case Kv3BlobValue blob: Type( 7 ); fours.Write( BitConverter.GetBytes( blob.Value.Length ) ); ones.Write( blob.Value ); break;
					case Kv3ArrayValue array:
						Type( 8 );
						fours.Write( BitConverter.GetBytes( array.Values.Count ) );
						foreach ( var item in array.Values ) Add( item );
						break;
					case Kv3ObjectValue data:
						Type( 9 );
						fours.Write( BitConverter.GetBytes( data.Members.Count ) );
						foreach ( var member in data.Members )
						{
							fours.Write( BitConverter.GetBytes( Index( member.Name ) ) );
							Add( member.Value );
						}
						break;
				}
			}
		}

		// An LZ4 block of nothing but bytes to copy
		static byte[] Literals( byte[] data ) => [0xF0, .. Enumerable.Repeat( (byte)255, (data.Length - 15) / 255 ), (byte)((data.Length - 15) % 255), .. data];

		// Repeats the byte before when three more follow, and copies the rest
		static byte[] Blocks( byte[] data )
		{
			var packed = new List<byte>( BitConverter.GetBytes( data.Length ) );
			for ( var at = 0; at < data.Length; )
			{
				var (mask, items) = (0, new List<byte>());
				for ( var i = 0; i < 16 && at < data.Length; i++ )
				{
					if ( at > 0 && at + 3 <= data.Length && data.AsSpan( at, 3 ).IndexOfAnyExcept( data[at - 1] ) < 0 )
					{
						mask |= 1 << i;
						items.AddRange( [0, 0] );
						at += 3;
					}
					else items.Add( data[at++] );
				}
				packed.AddRange( [(byte)mask, (byte)(mask >> 8), .. items] );
			}
			return [.. packed];
		}
	}

	static Kv3Value Everything() => Kv3TextSerializer.ParseValue( """
		{
			generic_data_type = "Test"
			model = resource:"models/a.vmdl"
			models = [ resource:"models/b.vmdl", resource:"models/c.vmdl" ]
			on = [ true, false, true ]
			numbers = [ 0, 1, -5, 90000000000, 0.0, 1.0, 2.5 ]
			none = ""
			bytes = #[ 01 02 03 03 03 03 03 03 03 03 04 ]
			more = { bytes = #[ 05 ] empty = [ ] blank = { } }
		}
		""" );

	[TestMethod]
	public void EveryBinaryEncodingIsRead()
	{
		foreach ( var (name, file) in Binaries( Everything() ) )
		{
			Assert.AreEqual( Show( Everything() ), Show( Kv3Source.Read( file ) ), name );
			CollectionAssert.AreEqual( new[] { "models/a.vmdl", "models/b.vmdl", "models/c.vmdl" }, Kv3Format.References( Kv3Source.Read( file ) ).ToArray(), name );
			Assert.AreEqual( "Test", ((Dictionary<string, object>)Kv3.Read( file ))["generic_data_type"], name );
		}

		// Blobs that take more than one frame each
		var blobs = new Kv3ArrayValue( [new byte[40_000], Enumerable.Range( 0, 50_000 ).Select( x => (byte)(x * x >> 8) ).ToArray(), new byte[3]] );
		var read = Kv3Source.Read( Kv3BinaryWriter.Write( blobs, Kv3Format.Generic ) ).Items();
		for ( var i = 0; i < 3; i++ ) CollectionAssert.AreEqual( ((Kv3BlobValue)blobs.Values[i]).Value, ((Kv3BlobValue)read[i]).Value );
	}

	[TestMethod]
	public void BinarySourcesAreReadAsText()
	{
		using var content = new TestContent();
		var format = Guid.NewGuid();
		content.Write( "a.kvtext", Kv3BinaryWriter.Write( Everything(), format ) );
		var compiler = new TextCompiler();
		Assert.IsFalse( content.Compile( "a.kvtext", null, compiler ).Failed );

		var read = Kv3TextSerializer.Parse( compiler.Text );
		Assert.AreEqual( format.ToString(), read.Header.FormatVersion, "Which says what version of a document it is" );
		Assert.AreEqual( Show( Everything() ), Show( read.Root ) );
	}

	sealed class TextCompiler : TypeCompiler
	{
		public string Text;

		public override string Identifier => "CompileText";
		public override string Extension => "kvtext";
		public override IReadOnlyList<(string, uint)> Versions => [("Text Version", 1)];

		public override void Compile( CompileContext context )
		{
			Text = context.ReadSourceText();
			Assert.AreEqual( Text, context.ReadInputText( "a.kvtext" ) );
			context.Data.Write( [] );
		}
	}

	[TestMethod]
	public void DamagedBinaryIsAnError()
	{
		var random = new Random( 1 );
		foreach ( var (name, file) in Binaries( Everything() ) )
		{
			for ( var length = 4; length < file.Length - 4; length++ ) Assert.ThrowsException<InvalidDataException>( () => Kv3Source.Read( file[..length] ), $"{name} of {length}" );
			for ( var i = 0; i < 2000; i++ )
			{
				var damaged = (byte[])file.Clone();
				for ( var j = 0; j < 3; j++ ) damaged[random.Next( 4, file.Length )] = (byte)random.Next( 256 );
				try { Kv3Source.Read( damaged ); }
				catch ( InvalidDataException ) { }
			}
		}

		static byte[] Unpacked( List<byte> values ) => [.. BitConverter.GetBytes( 0x03564B56 ), .. new Guid( "1b860500-f7d8-40c1-ad82-75a48267e714" ).ToByteArray(), .. new byte[16], .. BitConverter.GetBytes( 0 ), .. values];

		var deep = new List<byte>();
		for ( var i = 0; i < 100_000; i++ ) deep.AddRange( [(byte)Kv3BinaryWriter.Kind.Array, 1, 0, 0, 0] );
		Assert.ThrowsException<InvalidDataException>( () => Kv3Source.Read( Unpacked( deep ) ) );

		// Arrays of nothing take no space, however long they are
		var empty = new List<byte>( [(byte)Kv3BinaryWriter.Kind.Array, 100, 0, 0, 0] );
		for ( var i = 0; i < 100; i++ ) empty.AddRange( [(byte)Kv3BinaryWriter.Kind.UniformArray, 0, 0, 0, 1, (byte)Kv3BinaryWriter.Kind.Null] );
		Assert.ThrowsException<InvalidDataException>( () => Kv3Source.Read( Unpacked( empty ) ) );

		var compressed = Kv3BinaryWriter.Write( Everything(), Kv3Format.Generic );
		compressed[20] = 2;
		StringAssert.Contains( Assert.ThrowsException<InvalidDataException>( () => Kv3Source.Read( compressed ) ).Message, "compression 2" );
	}

	[TestMethod]
	public void SourcesCanBeBinary()
	{
		using var content = new TestContent();
		foreach ( var (name, file) in Binaries( Everything() ).Append( ("text", Encoding.UTF8.GetBytes( TextHeader + Kv3TextSerializer.WriteValue( Everything() ) )) ) )
		{
			content.Write( "one.vdata", file );
			var built = content.Build( "one.vdata" );
			Assert.AreEqual( "models/a.vmdl", ((Dictionary<string, object>)Kv3.Read( built.Block( "DATA" ) ))["model"], name );
			Assert.IsTrue( built.Has( "RERL" ), name );
		}

		content.Write( "one.vrman", TextHeader + "{ resourceManifest = [ \"a.vmat\", \"b.vmat\" ] }" );
		var expected = content.Build( "one.vrman" ).Block( "DATA" ).ToArray();
		content.Write( "two.vrman", Kv3BinaryWriter.Write( Kv3TextSerializer.ParseValue( "{ resourceManifest = [ \"a.vmat\", \"b.vmat\" ] }" ), Kv3Format.Generic ) );
		CollectionAssert.AreEqual( expected, content.Build( "two.vrman" ).Block( "DATA" ).ToArray() );
	}

	[TestMethod]
	public void ReadsLooselyTypedMembers()
	{
		var value = Kv3TextSerializer.ParseValue( """{ a = "2.5" b = 3 c = true d = [ 1, 2.5, "3" ] e = "no" }""" );
		Assert.AreEqual( 2.5f, value.GetFloat( "a" ) );
		Assert.AreEqual( 3f, value.GetFloat( "b" ) );
		Assert.IsTrue( value.GetBool( "b" ) );
		Assert.AreEqual( 1, value.GetInt( "c" ) );
		Assert.AreEqual( new Vector3( 1, 2.5f, 3 ), value.GetVector3( "d" ) );
		Assert.AreEqual( 7, value.GetInt( "e", 7 ) );
		Assert.AreEqual( "x", value.GetString( "missing", "x" ) );
	}
}
