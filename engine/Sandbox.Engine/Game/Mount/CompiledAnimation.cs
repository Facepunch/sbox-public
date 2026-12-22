using Sandbox.Animation;
using KV = System.Collections.Generic.Dictionary<string, object>;

namespace Sandbox.Mounting;

/// <summary>Publish compiled animation data with dependencies already bound by the caller.</summary>
public static class CompiledAnimation
{
	/// <summary>Bind secondary rigs in the order declared by the skeleton.</summary>
	public static Skeleton CreateSkeleton( string name, KV data, params ReadOnlySpan<Skeleton> secondary )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( data );
		var root = KeyValues3.Create();
		try
		{
			Copy( data, root );
			var refs = root.FindMember( "m_secondarySkeletons" );
			var count = refs.IsNull ? 0 : refs.GetArrayLength();
			if ( count != secondary.Length ) return null;
			var builder = new SkeletonBuilder( root );
			for ( int i = 0; i < count; i++ )
			{
				var rig = secondary[i];
				if ( rig is not { IsError: false } ) return null;
				var item = refs.GetArrayElement( i );
				item.SetMemberString( "m_skeleton", rig.ResourcePath.Replace( ':', '_' ) );
				builder.AddSecondarySkeleton( rig, item.GetMemberString( "m_attachToBoneID" ) );
			}
			return builder.Create( name );
		}
		finally { root.DeleteThis(); }
	}

	/// <summary>Create a clip from compressed tracks, binding secondary clips in their declared order.</summary>
	public static Clip CreateClip( string name, KV data, Skeleton skeleton, params ReadOnlySpan<Clip> secondary )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( data );
		if ( skeleton is not { IsError: false } ) return null;

		var builder = new ClipBuilder { Skeleton = skeleton };
		foreach ( var clip in secondary )
		{
			if ( clip is not { IsError: false } ) return null;
			builder.AddSecondaryAnimation( clip );
		}

		var root = KeyValues3.Create();
		try
		{
			Copy( data, root );
			return builder.Create( name, root );
		}
		finally { root.DeleteThis(); }
	}

	static unsafe void Copy( object value, KeyValues3 target, int depth = 0 )
	{
		if ( depth > 64 ) throw new System.IO.InvalidDataException( "Animation data is too deeply nested" );
		switch ( value )
		{
			case Dictionary<string, object> table:
				target.SetToEmptyTable();
				foreach ( var (key, member) in table ) Copy( member, target.FindOrCreateMember( key ), depth + 1 );
				break;
			case object[] array:
				target.SetToEmptyArray();
				foreach ( var item in array ) Copy( item, target.ArrayAddToTail(), depth + 1 );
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
