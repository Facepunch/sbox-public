using Borealis.Source2.Resources;
using NativeEngine;

namespace Sandbox.Animation;

internal static class CompiledAnimation
{
	internal static unsafe T Read<T>( byte[] bytes, Func<KeyValues3, T> create ) where T : Resource
	{
		var (_, offset, size) = ResourceFile.FindBlock( bytes, "DATA"u8 );
		KeyValues3 data;
		fixed ( byte* p = bytes ) data = ResourceReaderGlue.LoadKV3( (IntPtr)(p + offset), size );
		try
		{
			if ( data.IsNull )
			{
				// The managed reader also understands Valve's newer binary KV3 encodings.
				var root = Kv3.Read( bytes.AsSpan( offset, size ) );
				data = KeyValues3.Create();
				Copy( root, data );
			}
			return create( data );
		}
		finally
		{
			if ( !data.IsNull ) data.DeleteThis();
		}
	}

	internal static string ReferencePath( KeyValues3 value )
	{
		if ( value.IsNull ) return null;
		if ( !value.IsTable() ) return value.GetValueString();
		var path = value.GetMemberString( "Path" );
		if ( !string.IsNullOrEmpty( path ) ) return path;
		return Guid.TryParse( value.GetMemberString( "Id" ), out var id ) ? new ResourceId { Guid = id }.ResolvePath() : null;
	}

	static unsafe void Copy( object value, KeyValues3 target )
	{
		switch ( value )
		{
			case Dictionary<string, object> table:
				target.SetToEmptyTable();
				foreach ( var (key, member) in table ) Copy( member, target.FindOrCreateMember( key ) );
				break;
			case object[] array:
				target.SetToEmptyArray();
				foreach ( var item in array ) Copy( item, target.ArrayAddToTail() );
				break;
			case byte[] blob:
				fixed ( byte* ptr = blob ) target.SetToBinaryBlob( (IntPtr)ptr, blob.Length );
				break;
			case string s: target.SetValueString( s ); break;
			case bool b: target.SetValueBool( b ); break;
			case int i: target.SetValueInt( i ); break;
			case long l: target.SetValueInt64( l ); break;
			case uint u: target.SetValueUint64( u ); break;
			case ulong ul: target.SetValueUint64( ul ); break;
			case float f: target.SetValueFloat( f ); break;
			case double d: target.SetValueDouble( d ); break;
			case null: break;
			default: throw new System.IO.InvalidDataException( $"Unsupported animation field {value.GetType()}" );
		}
	}
}
