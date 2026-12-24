using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sandbox;

internal sealed partial class TypeLibraryScriptResolver
{
	/// <summary>
	/// A script's <c>ArrayPool&lt;T&gt;.Shared</c>. Script bodies run as the script engine's trusted code, so the runtime doesn't
	/// redirect their <c>get_Shared</c> as it does package code's, and the real property would hand them the pool trusted code
	/// rents from. Scripts get this property in its place: the same name and type, read from the runtime's pool for sandboxed
	/// code, the one package code gets.
	/// </summary>
	private static PropertyInfo GetSandboxedPoolProperty( Type pool ) => sandboxedPoolProperties.GetValue( pool, static pool => new SandboxedPoolProperty( pool ) );

	private static readonly ConditionalWeakTable<Type, PropertyInfo> sandboxedPoolProperties = new();

	private static bool IsClosedArrayPool( Type type ) => type.IsConstructedGenericType && !type.ContainsGenericParameters
		&& type.GetGenericTypeDefinition() == typeof( ArrayPool<> );

	/// <summary>
	/// The runtime's pool for sandboxed code. Its getter is public because Breen only calls public accessors of host types;
	/// the class is private, so nothing but the resolver names it.
	/// </summary>
	private static class SandboxedPool<T>
	{
		public static ArrayPool<T> Shared { get; } = Read();

		// A runtime without the hook has no pool for sandboxed code; there game code is unsandboxed and shares the one pool
		static ArrayPool<T> Read()
		{
			try
			{
				return GetSandboxedShared( null );
			}
			catch ( MissingMethodException )
			{
				return ArrayPool<T>.Shared;
			}
		}

		[UnsafeAccessor( UnsafeAccessorKind.StaticMethod, Name = "get_SandboxedShared" )]
		static extern ArrayPool<T> GetSandboxedShared( ArrayPool<T> _ );
	}

	/// <summary>
	/// <c>ArrayPool&lt;T&gt;.Shared</c>, read through <see cref="SandboxedPool{T}"/>. Breen binds a property by its name and
	/// declaring type and calls its getter.
	/// </summary>
	private sealed class SandboxedPoolProperty( Type pool ) : PropertyInfo
	{
		private readonly PropertyInfo source = typeof( SandboxedPool<> ).MakeGenericType( pool.GenericTypeArguments ).GetProperty( nameof( SandboxedPool<int>.Shared ) );

		public override string Name => nameof( ArrayPool<int>.Shared );
		public override Type DeclaringType => pool;
		public override Type ReflectedType => pool;
		public override Type PropertyType => pool;
		public override PropertyAttributes Attributes => PropertyAttributes.None;
		public override bool CanRead => true;
		public override bool CanWrite => false;
		public override Module Module => source.Module;
		public override int MetadataToken => source.MetadataToken;

		public override MethodInfo GetGetMethod( bool nonPublic ) => source.GetMethod;
		public override MethodInfo GetSetMethod( bool nonPublic ) => null;
		public override MethodInfo[] GetAccessors( bool nonPublic ) => [source.GetMethod];
		public override ParameterInfo[] GetIndexParameters() => [];

		public override object GetValue( object obj, BindingFlags invokeAttr, Binder binder, object[] index, CultureInfo culture ) =>
			source.GetValue( null, invokeAttr, binder, index, culture );

		public override void SetValue( object obj, object value, BindingFlags invokeAttr, Binder binder, object[] index, CultureInfo culture ) =>
			throw new MethodAccessException( "ArrayPool<T>.Shared is read-only." );

		public override object[] GetCustomAttributes( bool inherit ) => [];
		public override object[] GetCustomAttributes( Type attributeType, bool inherit ) => (object[])Array.CreateInstance( attributeType, 0 );
		public override IList<CustomAttributeData> GetCustomAttributesData() => [];
		public override bool IsDefined( Type attributeType, bool inherit ) => false;
		public override bool HasSameMetadataDefinitionAs( MemberInfo other ) => other is SandboxedPoolProperty;
		public override string ToString() => $"{PropertyType} {Name}";
	}
}
