using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace TestAssetCompiler;

/// <summary>Writes small FBX files, as text or binary, from the same description.</summary>
sealed class FbxFile
{
	public sealed record Element( string Name, object[] Values, Element[] Children );

	/// <summary>A name with the class it's of, which text and binary files put in different orders.</summary>
	public sealed record ObjectName( string Class, string Name );

	readonly List<Element> objects = [];
	readonly List<Element> connections = [];
	readonly List<Element> settings = [];

	public static Element Node( string name, object[] values, params Element[] children ) => new( name, values, children );

	public static Element Properties( params (string Name, object[] Values)[] properties ) =>
		Node( "Properties70", [], [.. properties.Select( x => Node( "P", [x.Name, "", "", "", .. x.Values] ) )] );

	public FbxFile Setting( string name, object value )
	{
		settings.Add( Node( "P", [name, "", "", "", value] ) );
		return this;
	}

	public FbxFile Add( string type, long id, string name, string kind, params Element[] children )
	{
		objects.Add( Node( type, [id, new ObjectName( type, name ), kind], children ) );
		return this;
	}

	public FbxFile Connect( long source, long target, string property = null )
	{
		connections.Add( property is null ? Node( "C", ["OO", source, target] ) : Node( "C", ["OP", source, target, property] ) );
		return this;
	}

	Element[] File( int version ) =>
	[
		Node( "FBXHeaderExtension", [], Node( "FBXHeaderVersion", [1003L] ), Node( "FBXVersion", [(long)version] ) ),
		Node( "GlobalSettings", [], Node( "Properties70", [], [.. settings] ) ),
		Node( "Objects", [], [.. objects] ),
		Node( "Connections", [], [.. connections] ),
	];

	public byte[] ToText( int version = 7400 )
	{
		var text = new StringBuilder( "; FBX 7.4.0 project file\n; ----\n\n" );
		foreach ( var element in File( version ) ) Write( element, "" );
		return Encoding.UTF8.GetBytes( text.ToString() );

		void Write( Element element, string indent )
		{
			text.Append( $"{indent}{element.Name}: " );
			if ( element.Values is [Array { } array] )
			{
				text.Append( $"*{array.Length} {{\n{indent}\ta: {string.Join( ",", array.Cast<IFormattable>().Select( x => x.ToString( null, CultureInfo.InvariantCulture ) ) )}\n{indent}}}\n" );
				return;
			}
			text.AppendJoin( ", ", element.Values.Select( Value ) );
			if ( element.Children.Length > 0 )
			{
				text.Append( " {\n" );
				foreach ( var child in element.Children ) Write( child, indent + "\t" );
				text.Append( $"{indent}}}" );
			}
			text.Append( '\n' );
		}

		static string Value( object value ) => value switch
		{
			string x => $"\"{x}\"",
			ObjectName x => $"\"{x.Class}::{x.Name}\"",
			IFormattable x => x.ToString( null, CultureInfo.InvariantCulture ),
			_ => throw new ArgumentException( $"{value}" ),
		};
	}

	public byte[] ToBinary( int version = 7400 )
	{
		var isWide = version >= 7500;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( "Kaydara FBX Binary  \0\u001a\0"u8 );
		writer.Write( version );
		foreach ( var element in File( version ) ) Write( element );
		writer.Write( new byte[isWide ? 25 : 13] );
		return stream.ToArray();

		void Word( long value )
		{
			if ( isWide ) writer.Write( value );
			else writer.Write( (uint)value );
		}

		void Write( Element element )
		{
			var start = stream.Position;
			Word( 0 );
			Word( element.Values.Length );
			Word( 0 );
			writer.Write( (byte)element.Name.Length );
			writer.Write( Encoding.ASCII.GetBytes( element.Name ) );
			var values = stream.Position;
			foreach ( var value in element.Values ) WriteValue( value );
			var valueBytes = stream.Position - values;
			foreach ( var child in element.Children ) Write( child );
			if ( element.Children.Length > 0 ) writer.Write( new byte[isWide ? 25 : 13] );

			var end = stream.Position;
			stream.Position = start;
			Word( end );
			Word( element.Values.Length );
			Word( valueBytes );
			stream.Position = end;
		}

		void WriteValue( object value )
		{
			switch ( value )
			{
				case long x:
					writer.Write( 'L' );
					writer.Write( x );
					break;
				case double x:
					writer.Write( 'D' );
					writer.Write( x );
					break;
				case string or ObjectName:
					var bytes = Encoding.UTF8.GetBytes( value is ObjectName name ? $"{name.Name}\0\u0001{name.Class}" : (string)value );
					writer.Write( 'S' );
					writer.Write( bytes.Length );
					writer.Write( bytes );
					break;
				case Array array:
					writer.Write( array switch { double[] => 'd', float[] => 'f', long[] => 'l', _ => 'i' } );
					var raw = new byte[Buffer.ByteLength( array )];
					Buffer.BlockCopy( array, 0, raw, 0, raw.Length );
					using ( var packed = new MemoryStream() )
					{
						// Long ones are packed, as exporters do
						var isPacked = raw.Length > 64;
						if ( isPacked )
						{
							using var deflate = new ZLibStream( packed, CompressionLevel.Optimal, leaveOpen: true );
							deflate.Write( raw );
						}
						else
						{
							packed.Write( raw );
						}
						writer.Write( array.Length );
						writer.Write( isPacked ? 1 : 0 );
						writer.Write( (int)packed.Length );
						writer.Write( packed.ToArray() );
					}
					break;
				default: throw new ArgumentException( $"{value}" );
			}
		}
	}
}
