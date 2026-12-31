using System.Globalization;
using System.Text;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

/// <summary>Writes elements as a text DMX file, each one inside the first that refers to it.</summary>
static class DmxWriter
{
	public static DmxElement Element( string type, string name = "", params (string Name, object Value)[] attributes )
	{
		var element = new DmxElement( type, name ) { Id = Guid.NewGuid() };
		foreach ( var (attribute, value) in attributes )
		{
			if ( value is not null ) element[attribute] = value;
		}
		return element;
	}

	public static byte[] Write( DmxElement root, int version = 22 )
	{
		var text = new StringBuilder( $"<!-- dmx encoding keyvalues2 4 format model {version} -->\n" );
		var written = new HashSet<DmxElement>();
		Write( root );
		return Encoding.UTF8.GetBytes( text.ToString() );

		void Write( DmxElement element )
		{
			written.Add( element );
			text.Append( $"\"{element.Type}\"\n{{\n\"id\" \"elementid\" \"{element.Id}\"\n\"name\" \"string\" \"{element.Name}\"\n" );
			foreach ( var (name, value) in element.Attributes )
			{
				if ( value is DmxElement other )
				{
					text.Append( $"\"{name}\" " );
					Refer( other );
					text.Append( '\n' );
				}
				else if ( value is Array array )
				{
					text.Append( $"\"{name}\" \"{TypeOf( value.GetType().GetElementType() )}_array\"\n[\n" );
					for ( var i = 0; i < array.Length; i++ )
					{
						if ( array.GetValue( i ) is DmxElement item ) Refer( item );
						else text.Append( $"\"{Text( array.GetValue( i ) )}\"" );
						text.Append( i + 1 < array.Length ? ",\n" : "\n" );
					}
					text.Append( "]\n" );
				}
				else
				{
					text.Append( $"\"{name}\" \"{TypeOf( value.GetType() )}\" \"{Text( value )}\"\n" );
				}
			}
			text.Append( "}\n" );
		}

		void Refer( DmxElement element )
		{
			if ( written.Contains( element ) ) text.Append( $"\"element\" \"{element.Id}\"" );
			else Write( element );
		}
	}

	static string TypeOf( Type type )
	{
		if ( type == typeof( DmxElement ) ) return "element";
		if ( type == typeof( Vector2 ) ) return "vector2";
		if ( type == typeof( Vector3 ) ) return "vector3";
		if ( type == typeof( Vector4 ) ) return "vector4";
		if ( type == typeof( Rotation ) ) return "quaternion";
		if ( type == typeof( Color32 ) ) return "color";
		if ( type == typeof( TimeSpan ) ) return "time";
		if ( type == typeof( float ) ) return "float";
		if ( type == typeof( int ) ) return "int";
		if ( type == typeof( bool ) ) return "bool";
		return "string";
	}

	static string Text( object value ) => value switch
	{
		bool x => x ? "1" : "0",
		TimeSpan x => x.TotalSeconds.ToString( "0.0000", CultureInfo.InvariantCulture ),
		Vector2 v => FormattableString.Invariant( $"{v.x} {v.y}" ),
		Vector3 v => FormattableString.Invariant( $"{v.x} {v.y} {v.z}" ),
		Vector4 v => FormattableString.Invariant( $"{v.x} {v.y} {v.z} {v.w}" ),
		Rotation r => FormattableString.Invariant( $"{r.x} {r.y} {r.z} {r.w}" ),
		Color32 c => $"{c.r} {c.g} {c.b} {c.a}",
		_ => Convert.ToString( value, CultureInfo.InvariantCulture ),
	};
}
