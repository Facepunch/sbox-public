using Sandbox.Internal;
using System.Reflection;
using Breen;

namespace Sandbox;

/// <summary>
/// Binds networking attributes to script entry points. Only declaration binding uses reflection.
/// Neither a receiver nor an argument list is captured by the cached callbacks.
/// </summary>
internal static class ScriptNetworkWrappers
{
	internal static readonly ScriptWrappers Instance = new(
		TypeLibraryScriptResolver.NetworkingAttributes, Configure );

	/// <summary>
	/// Reject malformed networking bodies before replacing the last working generation.
	/// The declaration compiler still defers name binding until a body runs.
	/// </summary>
	internal static ScriptDocument ParseFile( string source, string path )
	{
		var document = ScriptDocument.Parse( source, path );
		document.ValidateAttributedMembers( TypeLibraryScriptResolver.MayContainNetworkingAttribute );
		return document;
	}

	private static void Configure( ScriptMemberBuilder builder )
	{
		var member = builder.Member;
		var owner = member.DeclaringType;
		var receiver = owner.IsAssignableTo( typeof( Component ) ) || owner.IsAssignableTo( typeof( GameObjectSystem ) ) ||
			owner.IsAssignableTo( typeof( GameObject ) );

		if ( member is PropertyInfo indexer && indexer.GetIndexParameters().Length != 0 )
		{
			// ValidateUpdate has the physical source file needed for resource recovery.
			return;
		}

		if ( member is PropertyInfo { GetMethod.IsStatic: false, SetMethod.IsStatic: false } property && receiver &&
			!property.PropertyType.IsByRefLike && !property.PropertyType.IsByRef )
		{
			if ( property.GetCustomAttributes( typeof( SyncAttribute ), inherit: false ) is not [SyncAttribute attribute] )
			{
				throw new Breen.ScriptException( "SCR_WRAP", $"'{owner.Name}.{member.Name}' requires exactly one Sync attribute." );
			}

			var type = typeof( SyncProperty<,> ).MakeGenericType( owner, property.PropertyType );
			var sync = (ISyncProperty)Activator.CreateInstance( type, property, attribute );
			if ( (attribute.Flags & SyncFlags.Interpolate) != 0 && !owner.IsAssignableTo( typeof( GameObject ) ) )
			{
				builder.WrapGetter( sync.Get );
			}
			builder.WrapSetter( sync.Set );
			return;
		}

		if ( member is MethodInfo method && (method.IsStatic || receiver) && method.ReturnType == typeof( void ) &&
			!method.IsGenericMethod && !method.GetParameters().Any( p => p.ParameterType.IsByRef || p.ParameterType.IsByRefLike ) )
		{
			if ( method.GetCustomAttributes( typeof( RpcAttribute ), inherit: false ) is not [RpcAttribute rpc] )
			{
				throw new Breen.ScriptException( "SCR_WRAP", $"'{owner.Name}.{member.Name}' requires exactly one RPC attribute." );
			}

			builder.WrapMethod( new ScriptRpc( method, rpc ).Invoke );
			return;
		}

		throw new Breen.ScriptException( "SCR_WRAP", $"Unsupported networking declaration '{owner.Name}.{member.Name}'." );
	}

	/// <summary>
	/// Breen 1.0.16 omits indexers from its member declaration map. Use the emitted
	/// location for display and the declaring type's source file for resource recovery.
	/// </summary>
	internal sealed class SyncIndexerException( PropertyInfo indexer, PreparedScriptMetadata metadata ) : Exception( $"[Sync] cannot wrap an indexer on '{indexer.DeclaringType.Name}'." )
	{
		private readonly string sourceFile = metadata.Types.First( type => type.Type == indexer.DeclaringType ).Declaration.FilePath;

		internal Script.ScriptError Diagnostic()
		{
			var location = indexer.GetCustomAttribute<SourceLocationAttribute>( inherit: false );
			return new( "SCR_WRAP", Message, filePath: location?.Path ?? sourceFile, line: location?.Line ?? 0 )
			{
				ResourcePath = sourceFile
			};
		}
	}

	private interface ISyncProperty
	{
		Value Get( ScriptMethodCall call );
		Value Set( ScriptMethodCall call );
	}

	private sealed class SyncProperty<TOwner, T> : ISyncProperty where TOwner : class
	{
		private readonly string name;
		private readonly string typeName;
		private readonly int identity;
		private readonly Attribute[] attributes;
		private readonly Func<TOwner, T> read;
		private readonly Func<object, T> getter;

		/// <summary>
		/// Bind the typed getter once so equality checks can read any receiver without reflection.
		/// </summary>
		public SyncProperty( PropertyInfo property, SyncAttribute attribute )
		{
			name = property.Name;
			typeName = property.DeclaringType.FullName;
			identity = $"{typeName}.{name}".FastHash();
			attributes = [attribute];
			// Only Component checks the current value before writing a network property.
			if ( typeof( TOwner ).IsAssignableTo( typeof( Component ) ) )
			{
				read = property.GetMethod.CreateDelegate<Func<TOwner, T>>();
				getter = Read;
			}
		}

		private T Read( object instance ) => read( (TOwner)instance );

		/// <summary>
		/// Read the authored value before applying network interpolation.
		/// </summary>
		public Value Get( ScriptMethodCall call )
		{
			var original = call.InvokeOriginal();
			var buffer = call.Instance switch
			{
				Component component => component.GetNetworkInterpolation<T>( identity, name ),
				GameObjectSystem system => system.GetNetworkInterpolation<T>( identity, name ),
				_ => throw new InvalidOperationException()
			};
			return buffer is null ? original : Value.From( buffer.Query( Time.NowDouble ) );
		}

		/// <summary>
		/// Apply the setter only when the receiver can accept this write.
		/// </summary>
		public Value Set( ScriptMethodCall call )
		{
			var property = new WrappedPropertySet<T>
			{
				Value = call.Arguments[0].Get<T>(),
				Object = call.Instance,
				TypeName = typeName,
				PropertyName = name,
				MemberIdent = identity,
				Attributes = attributes
			};
			var write = new ScriptPropertyWrite<T>( call, getter );
			switch ( call.Instance )
			{
				case Component component:
					component.WriteNetworkProperty( property, write );
					break;
				case GameObjectSystem system:
					system.WriteNetworkProperty( property, write );
					break;
				case GameObject gameObject:
					gameObject.WriteNetworkProperty( property, write );
					break;
				default:
					throw new InvalidOperationException();
			}
			return default;
		}
	}

	private delegate void WriteArgument( TypeLibrary library, ref ByteStream stream, in Value value );

	private static void Write<T>( TypeLibrary library, ref ByteStream stream, in Value value ) =>
		library.ToBytes( value.Get<T>(), ref stream );

	private readonly ref struct Arguments( ReadOnlySpan<Value> arguments, WriteArgument[] writers ) : IRpcArguments
	{
		private readonly ReadOnlySpan<Value> values = arguments;

		/// <summary>
		/// The number of values sent with this RPC.
		/// </summary>
		public int Count => values.Length;

		/// <summary>
		/// Serialize each argument with its declared type.
		/// </summary>
		public void Write( TypeLibrary library, ref ByteStream stream )
		{
			for ( int i = 0; i < values.Length; i++ )
			{
				writers[i]( library, ref stream, in values[i] );
			}
		}

		public object[] Values()
		{
			var boxed = new object[values.Length];
			for ( int i = 0; i < boxed.Length; i++ )
			{
				boxed[i] = values[i].ToObject();
			}
			return boxed;
		}
	}

	private sealed class ScriptRpc
	{
		private readonly string name;
		private readonly string typeName;
		private readonly int identity;
		private readonly Attribute[] attributes;
		private readonly WriteArgument[] writers;
		private readonly MethodInfo method;
		private static readonly MethodInfo WriteMethod = typeof( ScriptNetworkWrappers ).GetMethod( nameof( Write ), BindingFlags.Static | BindingFlags.NonPublic );

		internal ScriptRpc( MethodInfo method, RpcAttribute rpc )
		{
			this.method = method;
			name = method.Name;
			typeName = method.DeclaringType.FullName.Replace( '+', '.' );
			var parameters = method.GetParameters();
			identity = MethodDescription.GetScriptIdentity( method );
			attributes = [rpc];
			writers = Array.ConvertAll( parameters, static p => WriteMethod.MakeGenericMethod( p.ParameterType ).CreateDelegate<WriteArgument>() );
		}

		internal Value Invoke( ScriptMethodCall call )
		{
			var m = new WrappedMethod
			{
				Object = call.Instance,
				IsStatic = call.Instance is null,
				TypeName = typeName,
				MethodName = name,
				MethodIdentity = identity,
				Attributes = attributes
			};
			var args = new Arguments( call.Arguments, writers );
			var script = new Rpc.ScriptCall( call, method );
			switch ( call.Instance )
			{
				case null:
					Rpc.OnCallRpcInternal( m, args, script );
					break;
				case Component component:
					Rpc.OnCallInstanceRpc( component.GameObject, component, m, args, script );
					break;
				case GameObjectSystem system:
					Rpc.OnCallInstanceRpc( system, m, args, script );
					break;
				case GameObject gameObject:
					Rpc.OnCallInstanceRpc( gameObject, null, m, args, script );
					break;
				default:
					throw new InvalidOperationException();
			}
			return default;
		}
	}
}
