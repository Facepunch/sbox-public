using System;
using Sandbox.Internal;

namespace Sandbox.Tests;

[TestClass]
public class MethodDelegateRefKindTests
{
	delegate ref int OutEcho( out int value );
	delegate ref int RefEcho( ref int value );
	delegate ref readonly int ReadOnlyEcho( ref int value );
	delegate int OutRead( out int value );
	delegate int InRead( in int value );
	delegate ref int InstanceRefEcho( RefKindTarget target, ref int value );
	delegate ref int InstanceOutEcho( RefKindTarget target, out int value );
	delegate ref int ScopedEcho( scoped ref int value );

	[Expose]
	public static class RefKindStatics
	{
		public static ref int Echo( ref int value ) => ref value;
		public static int Read( ref int value ) => value;
		public static int AddOne( int value ) => value + 1;
	}

	[Expose]
	public sealed class RefKindTarget
	{
		public ref int Echo( ref int value ) => ref value;
	}

	static readonly Lazy<TypeLibrary> Library = new( () =>
	{
		var library = new TypeLibrary();
		library.AddAssembly( typeof( RefKindStatics ).Assembly, false );
		return library;
	} );

	static MethodDescription Static( string name ) => Library.Value.GetType( typeof( RefKindStatics ) ).GetStaticMethod( name );
	static MethodDescription Instance( string name ) => Library.Value.GetType( typeof( RefKindTarget ) ).GetMethod( name );

	// Game code can declare its own ScopedRefAttribute; only the runtime's makes a parameter scoped
	[TestMethod]
	public void LookalikeScopedRefDoesNotMakeAParameterScoped()
	{
		var module = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly( new System.Reflection.AssemblyName( "FakeScopedRef" ), System.Reflection.Emit.AssemblyBuilderAccess.Run ).DefineDynamicModule( "FakeScopedRef" );
		module.SetCustomAttribute( new System.Reflection.Emit.CustomAttributeBuilder( typeof( System.Runtime.CompilerServices.RefSafetyRulesAttribute ).GetConstructor( [typeof( int )] ), [11] ) );

		var fake = module.DefineType( "System.Runtime.CompilerServices.ScopedRefAttribute", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed, typeof( Attribute ) );
		var fakeCtor = fake.DefineConstructor( System.Reflection.MethodAttributes.Public, System.Reflection.CallingConventions.Standard, [typeof( int )] );
		var ctorIl = fakeCtor.GetILGenerator();
		ctorIl.Emit( System.Reflection.Emit.OpCodes.Ldarg_0 );
		ctorIl.Emit( System.Reflection.Emit.OpCodes.Call, typeof( Attribute ).GetConstructor( System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, Type.EmptyTypes ) );
		ctorIl.Emit( System.Reflection.Emit.OpCodes.Ret );
		fake.CreateType();

		var holder = module.DefineType( "FakeScopedRefHolder", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed );
		var echo = holder.DefineMethod( "Echo", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, typeof( int ).MakeByRefType(), [typeof( int ).MakeByRefType()] );
		echo.DefineParameter( 1, System.Reflection.ParameterAttributes.None, "value" ).SetCustomAttribute( new System.Reflection.Emit.CustomAttributeBuilder( fakeCtor, [0] ) );
		var il = echo.GetILGenerator();
		il.Emit( System.Reflection.Emit.OpCodes.Ldarg_0 );
		il.Emit( System.Reflection.Emit.OpCodes.Ret );
		var holderType = holder.CreateType();

		var library = new TypeLibrary();
		library.AddAssembly( holderType.Assembly, true );
		var method = library.GetType( holderType ).GetStaticMethod( "Echo" );

		Assert.ThrowsException<ArgumentException>( () => method.CreateDelegate<ScopedEcho>() );
	}

	[TestMethod]
	public void OutDelegateCannotBindRefTarget()
	{
		var echo = Static( nameof( RefKindStatics.Echo ) );

		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate<OutEcho>() );
		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate( typeof( OutEcho ) ) );
	}

	[TestMethod]
	public void OutDelegateCannotBindRefTargetWithTarget()
	{
		var echo = Instance( nameof( RefKindTarget.Echo ) );
		var target = new RefKindTarget();

		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate<OutEcho>( target ) );
		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate( typeof( OutEcho ), target ) );
		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate<InstanceOutEcho>() );
	}

	[TestMethod]
	public void ReadOnlyReturnCannotBindMutableReturn()
	{
		var echo = Static( nameof( RefKindStatics.Echo ) );

		Assert.ThrowsException<ArgumentException>( () => echo.CreateDelegate<ReadOnlyEcho>() );
	}

	[TestMethod]
	public void ParameterRefKindMustMatch()
	{
		var read = Static( nameof( RefKindStatics.Read ) );

		Assert.ThrowsException<ArgumentException>( () => read.CreateDelegate<OutRead>() );
		Assert.ThrowsException<ArgumentException>( () => read.CreateDelegate<InRead>() );
	}

	[TestMethod]
	public void MatchingRefKindsStillBind()
	{
		var value = 5;
		ref var echoed = ref Static( nameof( RefKindStatics.Echo ) ).CreateDelegate<RefEcho>()( ref value );
		echoed = 7;
		Assert.AreEqual( 7, value );

		var target = new RefKindTarget();
		ref var bound = ref Instance( nameof( RefKindTarget.Echo ) ).CreateDelegate<RefEcho>( target )( ref value );
		bound = 9;
		Assert.AreEqual( 9, value );

		ref var open = ref Instance( nameof( RefKindTarget.Echo ) ).CreateDelegate<InstanceRefEcho>()( target, ref value );
		open = 11;
		Assert.AreEqual( 11, value );

		Assert.AreEqual( 3, Static( nameof( RefKindStatics.AddOne ) ).CreateDelegate<Func<int, int>>()( 2 ) );
	}
}
