using System;
using System.Buffers;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Sandbox.Engine;
using Sandbox.Internal;

namespace Sandbox.Tests;

/// <summary>
/// Verifies script execution, host API restrictions, and context lifetimes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ScriptSystemTests
{
	private GlobalContext previous;
	private GlobalContext context;

	// Scanning the assemblies is slow, so tests share one library unless they mutate it
	static readonly Lazy<TypeLibrary> SharedLibrary = new( CreateLibrary );

	static TypeLibrary CreateLibrary()
	{
		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );
		library.AddAssembly( typeof( ScriptSystemTests ).Assembly, false );
		return library;
	}

	/// <summary>
	/// Swap in a private library for tests that add or remove assemblies.
	/// </summary>
	private void UseOwnLibrary() => GlobalContext.Current = context = new GlobalContext { TypeLibrary = CreateLibrary() };

	[TestInitialize]
	public void Initialize()
	{
		previous = GlobalContext.Current;
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = SharedLibrary.Value };
	}

	/// <summary>
	/// Menu code cannot create a scripting runtime, even through direct context access.
	/// </summary>
	[TestMethod]
	public void MenuCannotLoadScripts()
	{
		var previousMenu = GlobalContext.Menu;
		try
		{
			GlobalContext.Menu = context;
			var error = Assert.ThrowsException<InvalidOperationException>( () => context.Scripting.Load( "return 1;" ) );
			StringAssert.Contains( error.Message, "Scripting is unavailable in the menu" );
		}
		finally
		{
			GlobalContext.Menu = previousMenu;
		}
	}

	/// <summary>
	/// Releases the async test host and restores the previous game context.
	/// </summary>
	[TestCleanup]
	public void Cleanup()
	{
		AsyncHost.Current = null;
		GlobalContext.Current = previous;
	}

	/// <summary>
	/// Network and console flags can be used as ordinary script values.
	/// </summary>
	[TestMethod]
	public void NetworkAndConsoleFlagsAreAvailable()
	{
		Assert.AreEqual( NetFlags.Reliable, context.Scripting.Run<NetFlags>( "return NetFlags.Reliable;" ) );
		Assert.AreEqual( ConVarFlags.Saved, context.Scripting.Run<ConVarFlags>( "return ConVarFlags.Saved;" ) );
	}

	/// <summary>
	/// Networking attributes cannot publish without wrappers through the catalog's case-insensitive names.
	/// Check both an ordinary file and a file that also contains a generated declaration.
	/// </summary>
	[TestMethod]
	[DataRow( "sync" )]
	[DataRow( "SYNC" )]
	[DataRow( "syncAttribute" )]
	[DataRow( "Sandbox.sync" )]
	[DataRow( "sandbox.SyncAttribute" )]
	public void NetworkingAttributesRejectNonCSharpNames( string attribute )
	{
		foreach ( var companion in new[] { "", "[Sync] public int Generated { get; set; }" } )
		{
			var source = $$"""
				class NetworkAttributeProbe : Component
				{
					{{companion}}
					[{{attribute}}] public int Value { get; set; }
				}
				""";
			var result = context.Scripting.LoadFile( "network.csx", source );
			Assert.IsFalse( result.Published, attribute );
			Assert.IsFalse( result.Success, attribute );
			Assert.IsFalse( result.RequiresReload, attribute );
			var error = result.Diagnostics.Single();
			Assert.AreEqual( "SCR_TYPE", error.Code, error.ToString() );
			Assert.AreEqual( "network.csx", error.FilePath );
			StringAssert.Contains( error.Message, attribute );
		}
	}

	/// <summary>
	/// The generator's supported attribute types remain available through short and qualified C# names.
	/// </summary>
	[TestMethod]
	[DataRow( "SyncAttribute", typeof( SyncAttribute ) )]
	[DataRow( "Sandbox.SyncAttribute", typeof( SyncAttribute ) )]
	[DataRow( "global::Sandbox.SyncAttribute", typeof( SyncAttribute ) )]
	[DataRow( "Rpc.BroadcastAttribute", typeof( Rpc.BroadcastAttribute ) )]
	[DataRow( "Sandbox.Rpc.HostAttribute", typeof( Rpc.HostAttribute ) )]
	[DataRow( "global::Sandbox.Rpc.OwnerAttribute", typeof( Rpc.OwnerAttribute ) )]
	public void NetworkingAttributeTypesRemainAvailable( string name, Type expected )
	{
		var script = context.Scripting.CreateScript( $"return new {name}();" );
		var attribute = script.RunAndReturn<object>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.IsNotNull( attribute );
		Assert.AreEqual( expected, attribute.GetType() );
	}

	/// <summary>
	/// Breen refuses the game's lookalike layout attributes, so no explicit layout is ever emitted.
	/// </summary>
	[TestMethod]
	public void ScriptUsingLookalikeLayoutAttributesDoesNotCompile()
	{
		UseOwnLibrary();
		context.TypeLibrary.AddAssembly( DefineLookalikeAttributes(), true );

		var script = context.Scripting.CreateScript( """
			[System.Runtime.InteropServices.StructLayout( 2 )]
			struct Overlap
			{
				[System.Runtime.InteropServices.FieldOffset( 0 )] public object Held;
				[System.Runtime.InteropServices.FieldOffset( 0 )] public string Shadow;
			}
			return 0;
			""" );

		Assert.IsFalse( script.Compile() );
		StringAssert.Contains( script.LastError?.Message, "changes runtime metadata" );

		var control = context.Scripting.CreateScript( """
			[ReservedNameProbe.Plain]
			struct Fine
			{
				public int Value;
			}
			return 0;
			""" );

		Assert.IsTrue( control.Compile(), control.LastError?.Message );
	}

	static readonly string[] LookalikeAttributeNames = ["System.Runtime.InteropServices.StructLayoutAttribute", "System.Runtime.InteropServices.FieldOffsetAttribute"];

	// Game code is registered whole, so these stand in for attributes a game assembly declares under the runtime's names
	static Assembly DefineLookalikeAttributes()
	{
		var module = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "ReservedNameProbe" ), AssemblyBuilderAccess.Run ).DefineDynamicModule( "ReservedNameProbe" );
		foreach ( var name in LookalikeAttributeNames )
		{
			var type = module.DefineType( name, TypeAttributes.Public | TypeAttributes.Sealed, typeof( Attribute ) );
			var constructor = type.DefineConstructor( MethodAttributes.Public, CallingConventions.Standard, [typeof( int )] );
			var il = constructor.GetILGenerator();
			il.Emit( OpCodes.Ldarg_0 );
			il.Emit( OpCodes.Call, typeof( Attribute ).GetConstructor( BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes ) );
			il.Emit( OpCodes.Ret );
			type.CreateType();
		}
		module.DefineType( "ReservedNameProbe.Plain", TypeAttributes.Public | TypeAttributes.Sealed, typeof( Attribute ) ).CreateType();
		return module.Assembly;
	}

	// The runtime's pool for sandboxed code, the one package code gets from ArrayPool<T>.Shared (ArrayPoolSandboxTest)
	static object SandboxedPool( Type element ) => typeof( ArrayPool<> ).MakeGenericType( element )
		.GetProperty( "SandboxedShared", BindingFlags.NonPublic | BindingFlags.Static ).GetValue( null );

	static object TrustedPool( Type element ) => typeof( ArrayPool<> ).MakeGenericType( element ).GetProperty( "Shared" ).GetValue( null );

	/// <summary>
	/// A script's ArrayPool&lt;T&gt;.Shared is the runtime's pool for sandboxed code, however it's spelled and wherever the
	/// script reads it, interpreted or compiled, and never the pool trusted code rents from.
	/// </summary>
	[TestMethod]
	[DataRow( "return System.Buffers.ArrayPool<int>.Shared;" )]
	[DataRow( "using System.Buffers; return ArrayPool<int>.Shared;" )]
	[DataRow( "System.Func<object> read = () => System.Buffers.ArrayPool<int>.Shared; return read();" )]
	[DataRow( "class PoolReader { public object Read() => System.Buffers.ArrayPool<int>.Shared; } return new PoolReader().Read();" )]
	[DataRow( "object pool = null; for ( var i = 0; i < 1000; i++ ) { pool = System.Buffers.ArrayPool<int>.Shared; } return pool;" )]
	public void ScriptArrayPoolIsThePackagePool( string source )
	{
		var script = context.Scripting.CreateScript( source );

		// Enough runs for the script to be compiled
		for ( var i = 0; i < 40; i++ )
		{
			var pool = script.RunAndReturn<object>();
			Assert.IsNull( script.LastError, script.LastError?.ToString() );
			Assert.AreNotSame( ArrayPool<int>.Shared, pool, "A script got the pool trusted code rents from" );
			Assert.AreSame( SandboxedPool( typeof( int ) ), pool );
		}
	}

	/// <summary>
	/// The same holds for every element type, including the script's own.
	/// </summary>
	[TestMethod]
	[DataRow( "return System.Buffers.ArrayPool<byte>.Shared;" )]
	[DataRow( "return System.Buffers.ArrayPool<string>.Shared;" )]
	[DataRow( "return System.Buffers.ArrayPool<Vector3>.Shared;" )]
	[DataRow( "class PoolItem { } return System.Buffers.ArrayPool<PoolItem>.Shared;" )]
	[DataRow( "struct PoolValue { public int X; } return System.Buffers.ArrayPool<PoolValue>.Shared;" )]
	public void ScriptArrayPoolIsThePackagePoolForEveryElementType( string source )
	{
		var script = context.Scripting.CreateScript( source );
		var pool = script.RunAndReturn<object>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );

		var element = pool.GetType().BaseType.GetGenericArguments()[0];
		Assert.AreEqual( typeof( ArrayPool<> ).MakeGenericType( element ), pool.GetType().BaseType );
		Assert.AreNotSame( TrustedPool( element ), pool, "A script got the pool trusted code rents from" );
		Assert.AreSame( SandboxedPool( element ), pool );
	}

	/// <summary>
	/// Rent and Return work. A reused array holds what game code last left in it, unless it was returned with clearArray,
	/// which clears it before the pool takes it back.
	/// </summary>
	[TestMethod]
	public void ScriptRentAndReturnWork()
	{
		var script = context.Scripting.CreateScript( """
			var pool = System.Buffers.ArrayPool<int>.Shared;
			var first = pool.Rent( 1024 );
			if ( first.Length < 1024 ) { return -1; }
			for ( var i = 0; i < first.Length; i++ ) { first[i] = 0x5EC12E7; }
			pool.Return( first, true );
			var dirty = 0;
			for ( var i = 0; i < first.Length; i++ ) { if ( first[i] != 0 ) { dirty++; } }
			var second = pool.Rent( 1024 );
			pool.Return( second, false );
			return dirty;
			""" );

		for ( var i = 0; i < 20; i++ )
		{
			Assert.AreEqual( 0, script.RunAndReturn<int>(), script.LastError?.ToString() );
		}
	}

	/// <summary>
	/// An array trusted code filled and returned never reaches a script, by reference or by its contents.
	/// </summary>
	[TestMethod]
	public void ScriptNeverRentsAnArrayTrustedCodeReturned()
	{
		const int Sentinel = 0x7A57ED;
		var script = context.Scripting.CreateScript( "var pool = System.Buffers.ArrayPool<int>.Shared; var rented = pool.Rent( 1024 ); pool.Return( rented, false ); return rented;" );

		for ( var i = 0; i < 20; i++ )
		{
			var secret = ArrayPool<int>.Shared.Rent( 1024 );
			secret.AsSpan().Fill( Sentinel );
			ArrayPool<int>.Shared.Return( secret );

			var rented = script.RunAndReturn<int[]>();
			Assert.IsNull( script.LastError, script.LastError?.ToString() );
			Assert.AreNotSame( secret, rented, "A script rented an array trusted code returned" );
			Assert.IsFalse( rented.Contains( Sentinel ), "A script rented an array holding what trusted code left in it" );
		}
	}

	/// <summary>
	/// An array a script returned, and kept, is never rented by trusted code.
	/// </summary>
	[TestMethod]
	public void TrustedCodeNeverRentsAnArrayAScriptReturned()
	{
		const int Sentinel = 0x5C121D7;
		var script = context.Scripting.CreateScript( """
			var pool = System.Buffers.ArrayPool<int>.Shared;
			var kept = pool.Rent( 1024 );
			for ( var i = 0; i < kept.Length; i++ ) { kept[i] = 0x5C121D7; }
			pool.Return( kept, false );
			return kept;
			""" );

		for ( var i = 0; i < 20; i++ )
		{
			var kept = script.RunAndReturn<int[]>();
			Assert.IsNull( script.LastError, script.LastError?.ToString() );

			var trusted = ArrayPool<int>.Shared.Rent( 1024 );
			ArrayPool<int>.Shared.Return( trusted );
			Assert.AreNotSame( kept, trusted, "Trusted code rented an array a script returned" );
			Assert.IsFalse( trusted.All( x => x == Sentinel ), "Trusted code rented an array holding what a script left in it" );
		}
	}

	/// <summary>
	/// Scripts reach no other pool: not the one trusted code rents from, by any spelling, not the runtime's pool under its own
	/// name, no pool factory and no pooled owner.
	/// </summary>
	[TestMethod]
	[DataRow( "return System.Buffers.ArrayPool<int>.Create();", "Call 'Create' is unavailable" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.Create( 1024, 8 );", "Call 'Create' is unavailable" )]
	[DataRow( "System.Func<System.Buffers.ArrayPool<int>> create = System.Buffers.ArrayPool<int>.Create; return create();", "GetMember 'Create' is unavailable" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.get_Shared();", "Call 'get_Shared' is unavailable" )]
	[DataRow( "System.Func<System.Buffers.ArrayPool<int>> read = System.Buffers.ArrayPool<int>.get_Shared; return read();", "GetMember 'get_Shared' is unavailable" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.SandboxedShared;", "GetMember 'SandboxedShared' is unavailable" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.get_SandboxedShared();", "Call 'get_SandboxedShared' is unavailable" )]
	[DataRow( "System.Buffers.ArrayPool<int>.Shared = null; return 0;", "This syntax is not supported" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.Shared.Shared;", "GetMember 'Shared' is unavailable" )]
	[DataRow( "return System.Buffers.MemoryPool<byte>.Shared;", "Construction requires a known target type" )]
	[DataRow( "return typeof( System.Buffers.ArrayPool<int> ).GetProperty( \"Shared\" );", "Call 'GetProperty' is unavailable" )]
	[DataRow( "return System.Buffers.ArrayPool<int>.Shared.GetType();", "Call 'GetType' is unavailable" )]
	[DataRow( "class OwnPool : System.Buffers.ArrayPool<int> { public override int[] Rent( int length ) => null; public override void Return( int[] array, bool clear ) { } public object Read() => Shared; } return new OwnPool().Read();", "has not approved a parameterless base constructor" )]
	public void ScriptReachesNoOtherPool( string source, string why )
	{
		var script = context.Scripting.CreateScript( source );
		Assert.IsFalse( script.Run(), source );
		Assert.IsNotNull( script.LastError, source );
		StringAssert.Contains( script.LastError.ToString(), why, $"Refused for another reason: {source}" );
	}

	/// <summary>
	/// Familiar builder names construct the real StringBuilder, which compiled addon C# uses too.
	/// </summary>
	[TestMethod]
	[DataRow( "var sb = new System.Text.StringBuilder();" )]
	[DataRow( "var sb = new StringBuilder();" )]
	[DataRow( "StringBuilder sb = new StringBuilder();" )]
	[DataRow( "System.Text.StringBuilder sb = new();" )]
	public void StringBuilderNamesUseRealBuilder( string declaration )
	{
		var script = context.Scripting.CreateScript( declaration + " return sb.Append(\"value=\").Append(42).AppendLine(\"!\").AppendLine();" );
		var result = script.RunAndReturn<object>();

		Assert.IsNull( script.LastError, script.LastError?.Message );
		Assert.IsInstanceOfType<System.Text.StringBuilder>( result );
		Assert.AreEqual( "value=42!" + Environment.NewLine + Environment.NewLine, result.ToString() );
	}

	/// <summary>
	/// A builder the host hands a script is the same type the script builds.
	/// </summary>
	[TestMethod]
	public void StringBuilderFromHostIsUsable()
	{
		var script = context.Scripting.CreateScript( "raw.Insert(0, \"<\").Append(\">\").Replace(\"a\", \"b\"); return raw.ToString() + raw.Length;" );
		script.SetArgument( "raw", new System.Text.StringBuilder( "a" ) );

		Assert.AreEqual( "<b>3", script.RunAndReturn<string>(), script.LastError?.Message );
		Assert.IsNull( script.LastError );
	}

	/// <summary>
	/// Every constructor and both string conversion overloads remain usable from scripts.
	/// </summary>
	[TestMethod]
	[DataRow( "", "" )]
	[DataRow( "16", "" )]
	[DataRow( "16, 64", "" )]
	[DataRow( "\"seed\"", "seed" )]
	[DataRow( "\"seed\", 16", "seed" )]
	[DataRow( "\"!seed!\", 1, 4, 16", "seed" )]
	public void StringBuilderConstructorsAndFormatting( string arguments, string initial )
	{
		var script = context.Scripting.CreateScript( $$"""
			var sb = new System.Text.StringBuilder({{arguments}});
			sb.Append("!");
			return sb.ToString() + sb.ToString(0, {{initial.Length}});
			""" );

		Assert.AreEqual( initial + "!" + initial, script.RunAndReturn<string>(), script.LastError?.Message );
		Assert.IsNull( script.LastError );
	}

	/// <summary>
	/// Builder support does not expose its implementation, reflection, or members beyond building text.
	/// </summary>
	[TestMethod]
	[DataRow( "return new StringBuilder().GetType();", "GetType" )]
	[DataRow( "return new StringBuilder().m_ChunkChars;", "m_ChunkChars" )]
	[DataRow( "return new StringBuilder().GetChunks();", "GetChunks" )]
	[DataRow( "return new StringBuilder(\"a\").GetRuneAt(0);", "GetRuneAt" )]
	[DataRow( "return StringBuilder.MoveChunks(new StringBuilder());", "MoveChunks" )]
	public void StringBuilderImplementationRemainsHidden( string source, string member )
	{
		var script = context.Scripting.CreateScript( source );

		Assert.IsFalse( script.Run(), source );
		Assert.IsNotNull( script.LastError );
		StringAssert.Contains( script.LastError.Message, member, "The script must fail on the hidden member itself" );
	}

	static bool HasPointer( Type type )
	{
		while ( type.HasElementType )
		{
			if ( type.IsPointer ) return true;
			type = type.GetElementType();
		}
		return type.IsFunctionPointer;
	}

	/// <summary>
	/// The real builder is registered with a member whitelist: every member the old locked wrapper offered,
	/// nothing that hands out its chunks, and nothing that takes a pointer, which reflection would accept as an IntPtr.
	/// </summary>
	[TestMethod]
	public void StringBuilderCatalogPreservesRestrictions()
	{
		var resolver = new TypeLibraryScriptResolver( SharedLibrary.Value );
		Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveType( "System.Text.StringBuilder" ) );
		Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
		Assert.IsNull( resolver.ResolveType( "System.Text.EncodingProvider" ) );

		var description = SharedLibrary.Value.GetType( typeof( System.Text.StringBuilder ) );
		Assert.IsNotNull( description );
		Assert.IsFalse( description.Methods.Any( method => method.Parameters.Any( parameter => HasPointer( parameter.ParameterType ) ) ),
			"The catalog must not offer StringBuilder.Append( char*, int )" );
		Assert.AreEqual( 2, description.Methods.Count( method => method.Name == "ToString" ) );

		var members = new System.Collections.Generic.List<MemberInfo>();
		resolver.GetMembers( typeof( System.Text.StringBuilder ), members );
		Assert.AreEqual( 6, members.OfType<ConstructorInfo>().Count() );
		Assert.AreEqual( 2, members.OfType<MethodInfo>().Count( method => method.Name == "ToString" ) );
		Assert.IsFalse( members.OfType<MethodBase>().Any( method => method.GetParameters().Any( parameter => parameter.ParameterType.IsByRefLike || HasPointer( parameter.ParameterType ) ) ) );
		Assert.IsFalse( members.Any( member => member.Name is "GetType" or "m_ChunkChars" or "GetChunks" or "EnumerateRunes" or "GetRuneAt" or "TryGetRuneAt" or "MoveChunks" ) );

		foreach ( var name in new[] { "Append", "AppendLine", "AppendFormat", "AppendJoin", "Insert", "Replace", "Remove", "Clear", "CopyTo", "EnsureCapacity", "Length", "Capacity", "MaxCapacity", "Chars" } )
			Assert.IsTrue( members.Any( member => member.Name == name ), name );
	}

	/// <summary>
	/// The builder is an ordinary catalog type: it arrives with the intrinsic types, a user's own StringBuilder
	/// makes the short name ambiguous like any other clash, and qualified names pick either one.
	/// </summary>
	[TestMethod]
	public void StringBuilderNamesFollowCatalogPrecedence()
	{
		var library = new TypeLibrary();
		try
		{
			var resolver = new TypeLibraryScriptResolver( library );
			Assert.IsNull( resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveType( "System.Text.StringBuilder" ) );

			library.AddIntrinsicTypes();
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveType( "System.Text.StringBuilder" ) );

			var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
				new AssemblyName( "ScriptBuilderPrecedence" ), System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect );
			var userType = assembly.DefineDynamicModule( "Types" ).DefineType( "User.StringBuilder", TypeAttributes.Public ).CreateType();
			resolver.IncomingAssemblies = [assembly];
			Assert.ThrowsException<Breen.ScriptException>( () => resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( userType, resolver.ResolveType( "User.StringBuilder" ) );
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveType( "System.Text.StringBuilder" ) );
		}
		finally
		{
			library.Dispose();
		}
	}

	/// <summary>
	/// Like every catalog type, an editor alias can't hide the builder's own names, including aliases changed after lookup.
	/// </summary>
	[TestMethod]
	public void StringBuilderNamesWinOverAliases()
	{
		var library = new TypeLibrary();
		try
		{
			library.AddIntrinsicTypes();
			var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
				new AssemblyName( "ScriptBuilderAliases" ), System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect );
			var builder = assembly.DefineDynamicModule( "Types" ).DefineType( "User.CustomBuilder", TypeAttributes.Public );
			builder.SetCustomAttribute( new System.Reflection.Emit.CustomAttributeBuilder(
				typeof( AliasAttribute ).GetConstructor( [typeof( string[] )] ), [new[] { "StringBuilder", "System.Text.StringBuilder" }] ) );
			var userType = builder.CreateType();
			var resolver = new TypeLibraryScriptResolver( library );

			library.AddAssembly( assembly, true );
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveType( "System.Text.StringBuilder" ) );

			library.GetType( userType ).Aliases[0] = "RenamedBuilder";
			Assert.AreSame( typeof( System.Text.StringBuilder ), resolver.ResolveTypeFallback( "StringBuilder", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( userType, resolver.ResolveTypeFallback( "RenamedBuilder", Breen.ResolveFilter.AnyType ) );
		}
		finally
		{
			library.Dispose();
		}
	}

	/// <summary>
	/// The shared catalog also retains ActionGraph's existing ref-struct and pointer parameter restrictions.
	/// </summary>
	[TestMethod]
	public void StringBuilderActionGraphMembersExcludeRefStructs()
	{
		var loader = new Sandbox.ActionGraphs.TypeLoader( () => SharedLibrary.Value );
		foreach ( var name in new[] { "Append", "AppendLine", "Insert", "CopyTo" } )
		{
			var methods = loader.GetMethods( typeof( System.Text.StringBuilder ), name );
			Assert.IsTrue( methods.Count > 0, name );
			Assert.IsFalse( methods.Any( method => method.GetParameters().Any( parameter => parameter.ParameterType.IsByRefLike || HasPointer( parameter.ParameterType ) ) ), name );
		}
	}

	/// <summary>
	/// Sandbox addons can name VideoPlayer in scripts and build it, control playback and set its volume from action graphs.
	/// </summary>
	[TestMethod]
	public void VideoPlayerIsAvailableToScriptsAndActionGraphs()
	{
		var script = context.Scripting.CreateScript( "return typeof(VideoPlayer);" );
		Assert.AreSame( typeof( VideoPlayer ), script.RunAndReturn<Type>(), script.LastError?.ToString() );

		var loader = new Sandbox.ActionGraphs.TypeLoader( () => SharedLibrary.Value );
		Assert.AreSame( typeof( VideoPlayer ), loader.TypeFromIdentifier( "Sandbox.VideoPlayer" ) );
		Assert.AreEqual( 1, loader.GetConstructors( typeof( VideoPlayer ) ).Count );

		foreach ( var name in new[] { "Play", "Pause", "Resume", "Seek" } )
		{
			Assert.IsTrue( loader.GetMethods( typeof( VideoPlayer ), name ).Count > 0, name );
		}

		foreach ( var name in new[] { "PlaybackTime", "Duration", "Texture", "Audio" } )
		{
			var property = loader.GetProperty( typeof( VideoPlayer ), name );
			Assert.IsNotNull( property, name );
			Assert.IsTrue( loader.CanRead( property ), name );
		}

		Assert.IsTrue( loader.CanWrite( loader.GetProperty( typeof( VideoPlayer ), "OnFinished" ) ) );
		Assert.IsTrue( loader.CanWrite( loader.GetProperty( typeof( VideoPlayer.AudioAccessor ), "Volume" ) ) );
	}

	[Expose]
	public sealed class Host
	{
		public int Value { get; set; }
		public int ReadOnly { get; private set; } = 4;
		public int WriteOnly { private get; set; }
		public readonly int Field = 7;
		public int Read( int offset = 1 ) => Value + offset;
		public int Fail() => throw new InvalidOperationException( "Host failed" );
		private int Hidden() => 42;
		public Script Recursive { get; set; }
		public bool Reenter() => Recursive.Run();
		public string NestedError { get; private set; }
		public void Cascade()
		{
			var next = GlobalContext.Current.Scripting.CreateScript( "Host.Cascade();" );
			next.SetArgument( "Host", this );
			if ( !next.Run() ) NestedError = next.LastError.Message;
		}
	}

	public sealed class UnexposedHost
	{
		public int Value => 99;
	}

	[TestMethod]
	public void InputsExpireOnSuccessAndFailure()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return Number * 2;" );
		script.SetArgument( "Number", 3 );
		Assert.AreEqual( 6, script.RunAndReturn<int>() );
		Assert.IsNull( script.LastError );
		Assert.AreEqual( 0, script.RunAndReturn<int>() );
		Assert.IsNotNull( script.LastError );
		script.SetArgument( "Number", 4L );
		Assert.AreEqual( 8L, script.RunAndReturn<long>() );

		var failure = GlobalContext.Current.Scripting.CreateScript( "Host.Value++; Host.Fail();" );
		var host = new Host();
		failure.SetArgument( "Host", host );
		Assert.IsFalse( failure.Run() );
		Assert.AreEqual( "Host failed", failure.LastError.Message );
		Assert.AreEqual( 1, host.Value );
		Assert.IsFalse( failure.Run() );
		Assert.AreEqual( 1, host.Value );
	}

	[TestMethod]
	public void MissingReceiversReportBindingErrorsAndScriptWritesExpire()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "if (Skip) return 7; return Player.Read(1);" );
		script.SetArgument( "Skip", true );
		// rc.1 needs receiver types before compiling even an untaken branch.
		Assert.IsFalse( script.Run() );
		StringAssert.Contains( script.LastError.Message, "Player" );
		script.SetArgument( "Skip", true );
		script.SetArgument<Host>( "Player", null );
		Assert.AreEqual( 7, script.RunAndReturn<int>(), script.LastError?.Message );
		script.SetArgument( "Skip", false );
		Assert.IsFalse( script.Run() );
		StringAssert.Contains( script.LastError.Message, "Player" );
		script.SetArgument( "Skip", false );
		script.SetArgument<Host>( "Player", null );
		Assert.IsFalse( script.Run() );

		var writes = GlobalContext.Current.Scripting.CreateScript( "if (Write) X = 42; return X;" );
		writes.SetArgument( "Write", true );
		writes.SetArgument( "X", 0 );
		Assert.AreEqual( 42, writes.RunAndReturn<int>(), writes.LastError?.Message );
		writes.SetArgument( "Write", false );
		Assert.IsFalse( writes.Run() );
	}

	[TestMethod]
	public void ErrorsHaveSourceRangesAndReturnConversionFailures()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return Missing;" );
		Assert.IsFalse( script.Run() );
		Assert.AreEqual( 7, script.LastError.Start );
		Assert.AreEqual( 7, script.LastError.Length );
		Assert.AreEqual( script.LastError.Message, script.LastError.ToString() );
		script.SetArgument( "Missing", new Host() );
		Assert.AreEqual( 0, script.RunAndReturn<int>() );
		Assert.AreEqual( "SCR_RETURN_TYPE", script.LastError.Code );
		Assert.AreEqual( 0, GlobalContext.Current.Scripting.CreateScript( "var local = 1;" ).RunAndReturn<int>() );
		Assert.ThrowsException<Script.ScriptException>( () => GlobalContext.Current.Scripting.Run<int>( "return (;" ) );
		Assert.ThrowsException<Script.ScriptException>( () => GlobalContext.Current.Scripting.Run<int>( "var local = 1;" ) );
		Assert.ThrowsException<InvalidCastException>( () => GlobalContext.Current.Scripting.Run<int>( "return 1.0;" ) );
	}

	[TestMethod]
	public void LocalsLoopsOperatorsAndHostMetadataWork()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "long total = 0; for (var i = 0; i < 10; i++) { if (i < 5) total += i; else total += 2; } return total;" );
		Assert.AreEqual( 20L, script.RunAndReturn<long>() );
		Assert.AreEqual( 20L, script.RunAndReturn<long>() );
		Assert.IsTrue( GlobalContext.Current.Scripting.CreateScript( "return true || Missing.Read();" ).RunAndReturn<bool>() );
		Assert.IsFalse( GlobalContext.Current.Scripting.CreateScript( "return false && Missing.Read();" ).RunAndReturn<bool>() );
		var vector = GlobalContext.Current.Scripting.CreateScript( "return new Vector3(4, 5, 6) * 100;" );
		var result = vector.RunAndReturn<Vector3>();
		Assert.IsNull( vector.LastError, vector.LastError?.ToString() );
		Assert.AreEqual( new Vector3( 400, 500, 600 ), result );
		Assert.AreEqual( 10.0, GlobalContext.Current.Scripting.Run<double>( "return Math.Cos(0) * 10;" ) );
		Assert.IsTrue( GlobalContext.Current.Scripting.CreateScript( "return Time.Now + RealTime.Now;" ).Run() );
		var member = GlobalContext.Current.Scripting.CreateScript( "return Player.Read(1);" );
		member.SetArgument( "Player", new Host { Value = 2 } );
		Assert.AreEqual( 3, member.RunAndReturn<int>(), member.LastError?.Message );
	}

	[TestMethod]
	[DataRow( "return new Vector3(4, 5, 6) * 100;" )]
	[DataRow( "return 100 * new Vector3(4, 5, 6);" )]
	[DataRow( "return new Vector3(4, 5, 6) * 100.0f;" )]
	public void VectorMultiplicationSelectsTheScalarOverload( string source )
	{
		var script = GlobalContext.Current.Scripting.CreateScript( source );
		Assert.IsTrue( script.Compile(), script.LastError?.Message );
		var result = script.RunAndReturn<Vector3>();
		Assert.IsNull( script.LastError, script.LastError?.Message );
		Assert.AreEqual( new Vector3( 400, 500, 600 ), result );
	}

	[TestMethod]
	public void PrivateMembersAccessorsAndUnregisteredTypesAreDenied()
	{
		foreach ( var source in new[] { "Host.Hidden();", "Host.ReadOnly = 10;", "return Host.WriteOnly;", "Host.Field = 8;" } )
		{
			var script = GlobalContext.Current.Scripting.CreateScript( source );
			script.SetArgument( "Host", new Host() );
			Assert.IsFalse( script.Run(), source );
		}
		var denied = GlobalContext.Current.Scripting.CreateScript( "return Target.Value;" );
		denied.SetArgument( "Target", new UnexposedHost() );
		Assert.IsFalse( denied.Run() );
		Assert.IsFalse( GlobalContext.Current.Scripting.CreateScript( "return System.IO.File.ReadAllText(\"secret\");" ).Run() );
		Assert.IsFalse( GlobalContext.Current.Scripting.CreateScript( "return new UnexposedHost();" ).Run() );
	}

	[TestMethod]
	public void ConstructedGenericInputsUseApprovedMembers()
	{
		var items = new System.Collections.Generic.List<int> { 2, 3 };
		var script = GlobalContext.Current.Scripting.CreateScript( "Items.Add(4); return Items[0] + Items.Count;" );
		script.SetArgument( "Items", items );
		Assert.AreEqual( 5, script.RunAndReturn<int>(), script.LastError?.Message );
		Assert.AreEqual( 3, items.Count );
	}

	[TestMethod]
	public void IdleScriptsReleaseRemovedTypesAfterHotload()
	{
		UseOwnLibrary();
		var type = AnalyzeTemporaryType();
		context.OnHotload();

		// Don't run another script. An idle editor should release the old catalog too.
		for ( var i = 0; type.IsAlive && i < 10; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( type.IsAlive );
		GC.KeepAlive( context );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	private WeakReference AnalyzeTemporaryType()
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "ScriptHost" ), AssemblyBuilderAccess.RunAndCollect );
		var builder = assembly.DefineDynamicModule( "Types" ).DefineType( "RetiringHost", TypeAttributes.Public );
		builder.DefineField( "Score", typeof( int ), FieldAttributes.Public | FieldAttributes.Static );
		var type = builder.CreateType();
		context.TypeLibrary.AddAssembly( type.Assembly, true );

		const string source = "RetiringHost.";
		var analysis = context.Scripting.Analyze( source );
		Assert.IsTrue( analysis.GetCompletions( source.Length ).Items.Any( item => item.Label == "Score" ) );
		context.TypeLibrary.RemoveAssembly( type.Assembly );
		return new WeakReference( type );
	}

	[TestMethod]
	public void InstancesAreIndependentAndHotloadInvalidatesPermissions()
	{
		UseOwnLibrary();
		var first = GlobalContext.Current.Scripting.CreateScript( "return Host.Read(1);" );
		var second = GlobalContext.Current.Scripting.CreateScript( "return Host.Read(1);" );
		first.SetArgument( "Host", new Host { Value = 10 } );
		second.SetArgument( "Host", new Host { Value = 20 } );
		Assert.AreEqual( 11, first.RunAndReturn<int>(), first.LastError?.Message );
		Assert.AreEqual( 21, second.RunAndReturn<int>() );
		context.OnHotload();
		first.SetArgument( "Host", new Host { Value = 30 } );
		Assert.AreEqual( 31, first.RunAndReturn<int>() );
		Assert.IsFalse( second.Run() );
		context.TypeLibrary.RemoveAssembly( typeof( Host ).Assembly );
		context.OnHotload();
		first.SetArgument( "Host", new Host() );
		Assert.IsFalse( first.Run() );
	}

	[TestMethod]
	public void OptionalArgumentsUseTheirDeclaredDefaults()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return Player.Read();" );
		script.SetArgument( "Player", new Host() );
		Assert.AreEqual( 1, script.RunAndReturn<int>() );
		Assert.IsNull( script.LastError );
	}

	[TestMethod]
	public void ContextsAreIsolatedAndOldScriptsDispose()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return 42;" );
		var other = new GlobalContext { TypeLibrary = context.TypeLibrary };
		GlobalContext.Current = other;
		Assert.IsFalse( script.Run() );
		Assert.AreNotSame( context.Scripting, other.Scripting );
		GlobalContext.Current = context;
		Assert.AreEqual( 42, script.RunAndReturn<int>() );
		context.TypeLibrary = new TypeLibrary();
		Assert.IsFalse( script.Run() );
		StringAssert.Contains( script.LastError.Message, "ended" );
		var fresh = GlobalContext.Current.Scripting.CreateScript( "return 1;" );
		context.Shutdown();
		Assert.IsFalse( fresh.Run() );
	}

	/// <summary>
	/// Direct runs report runaway loops and guard recursive calls through the host.
	/// </summary>
	[TestMethod]
	public void LoopsAndReentryAreBounded()
	{
		var loop = Assert.ThrowsException<Script.ScriptException>( () => GlobalContext.Current.Scripting.Run<int>( "while (true) { } return 0;" ) );
		Assert.AreEqual( "SCR_LOOP", loop.Code );
		var host = new Host();
		host.Recursive = GlobalContext.Current.Scripting.CreateScript( "return Host.Reenter();" );
		host.Recursive.SetArgument( "Host", host );
		Assert.IsFalse( host.Recursive.RunAndReturn<bool>() );
		var cascade = GlobalContext.Current.Scripting.CreateScript( "Host.Cascade();" );
		cascade.SetArgument( "Host", host );
		Assert.IsTrue( cascade.Run() );
		StringAssert.Contains( host.NestedError, "depth limit" );
	}

	[TestMethod]
	public void DirectRunsPreserveContextAndReleaseDepthAfterFailure()
	{
		var system = GlobalContext.Current.Scripting;
		for ( int i = 0; i < 40; i++ )
			Assert.ThrowsException<Script.ScriptException>( () => system.Run<int>( "return Missing;" ) );
		Assert.AreEqual( 100000, system.Run<int>( "var total = 0; for (var i = 0; i < 100000; i++) total++; return total;" ) );

		GlobalContext.Current = new GlobalContext { TypeLibrary = context.TypeLibrary };
		Assert.ThrowsException<InvalidOperationException>( () => system.Run<int>( "return 1;" ) );
		GlobalContext.Current = context;
		context.Shutdown();
		Assert.ThrowsException<InvalidOperationException>( () => system.Run<int>( "return 1;" ) );
	}

	[TestMethod]
	public void PublicApiDoesNotExposeBreen()
	{
		foreach ( var type in new[] { typeof( Script ), typeof( ScriptSystem ), typeof( Script.ScriptError ), typeof( Script.ScriptException ), typeof( ScriptInvocation<> ), typeof( ScriptInvocation<,> ), typeof( IScriptInvocation ) } )
		{
			AssertNoBreen( type );
			foreach ( var implemented in type.GetInterfaces() ) AssertNoBreen( implemented );
			foreach ( var method in type.GetMethods( BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly ) )
			{
				AssertNoBreen( method.ReturnType );
				foreach ( var argument in method.GetGenericArguments() ) AssertNoBreen( argument );
				foreach ( var parameter in method.GetParameters() )
					AssertNoBreen( parameter.ParameterType );
			}
		}
	}

	/// <summary>
	/// Supplies a controlled asynchronous operation and records where its script resumes.
	/// </summary>
	[Expose]
	public sealed class AsyncHost
	{
		/// <summary>
		/// Durable host input for named script functions, independent of temporary invocation arguments.
		/// </summary>
		public static AsyncHost Current { get; set; }

		internal readonly TaskCompletionSource<int> Completion = new();
		internal GlobalContext ResumedContext;
		internal int ResumedThread;

		/// <summary>
		/// Suspends until the test completes the host operation.
		/// </summary>
		public Task<int> Wait() => Completion.Task;

		/// <summary>
		/// Records the script's continuation context before returning its result.
		/// </summary>
		public int Finish( int value )
		{
			ResumedContext = GlobalContext.Current;
			ResumedThread = Environment.CurrentManagedThreadId;
			return value + 1;
		}
	}

	private Task<int> StartAsyncScript( AsyncHost host )
	{
		AsyncHost.Current = host;
		var task = context.Scripting.Run<Task<int>>( "async Task<int> Read() { var host = AsyncHost.Current; var value = await host.Wait(); return host.Finish(value); } return Read();" );
		Assert.IsNotNull( task );
		return task;
	}

	/// <summary>
	/// A worker completing a host task only queues work; the owning context resumes it on its tick.
	/// </summary>
	[TestMethod]
	public void AsyncScriptsResumeOnTheirOwningContextTick()
	{
		var host = new AsyncHost();
		var task = StartAsyncScript( host );
		var worker = new System.Threading.Thread( () => host.Completion.SetResult( 41 ) );
		worker.Start();
		worker.Join();
		Assert.IsFalse( task.IsCompleted );

		var other = new GlobalContext { TypeLibrary = context.TypeLibrary };
		using ( new GlobalContext.GlobalContextScope( other ) )
		{
			other.TickScripting();
			Assert.IsFalse( task.IsCompleted );
		}

		context.TickScripting();
		Assert.IsTrue( task.IsCompletedSuccessfully );
		Assert.AreEqual( 42, task.Result );
		Assert.AreSame( context, host.ResumedContext );
		Assert.AreEqual( Environment.CurrentManagedThreadId, host.ResumedThread );
	}

	/// <summary>
	/// Failed and cancelled host operations complete the script task without running the rest of its body.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void AsyncScriptsPropagateHostFailure( bool cancelled )
	{
		var host = new AsyncHost();
		var task = StartAsyncScript( host );
		if ( cancelled )
		{
			host.Completion.SetCanceled();
		}
		else
		{
			host.Completion.SetException( new InvalidOperationException( "Host failed" ) );
		}

		context.TickScripting();
		Assert.IsTrue( task.IsCompleted );
		Assert.AreEqual( cancelled, task.IsCanceled );
		Assert.AreEqual( !cancelled, task.IsFaulted );
		if ( !cancelled ) StringAssert.Contains( task.Exception.ToString(), "Host failed" );
		Assert.IsNull( host.ResumedContext );
	}

	/// <summary>
	/// Hotload and context teardown prevent suspended scripts from executing stale code.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void AsyncScriptsStopWhenTheirOwnerChanges( bool shutdown )
	{
		var host = new AsyncHost();
		var task = StartAsyncScript( host );
		if ( shutdown )
		{
			context.Shutdown();
		}
		else
		{
			context.Scripting.InvalidateBindings();
		}

		host.Completion.SetResult( 41 );
		context.TickScripting();
		Assert.IsTrue( task.IsCompleted );
		Assert.IsFalse( task.IsCompletedSuccessfully );
		_ = task.Exception;
		Assert.IsNull( host.ResumedContext );
	}

	/// <summary>
	/// Task-returning functions without a result also resume, and each frame processes only a bounded batch.
	/// </summary>
	[TestMethod]
	public void AsyncScriptsWithoutResultsAreBatchedAcrossTicks()
	{
		var hosts = Enumerable.Range( 0, 101 ).Select( _ => new AsyncHost() ).ToArray();
		var tasks = hosts.Select( host =>
		{
			AsyncHost.Current = host;
			return context.Scripting.Run<Task>( "async System.Threading.Tasks.Task Read() { await AsyncHost.Current.Wait(); } return Read();" );
		} ).ToArray();

		// A shared task can dispatch its extra awaiters through the ThreadPool. Each completion here
		// has one awaiter, so all script continuations are queued before the first tick.
		foreach ( var host in hosts )
		{
			host.Completion.SetResult( 1 );
		}

		context.TickScripting();
		Assert.AreEqual( 100, tasks.Count( task => task.IsCompletedSuccessfully ) );
		context.TickScripting();
		Assert.IsTrue( tasks.All( task => task.IsCompletedSuccessfully ) );
	}

	/// <summary>
	/// Task declaration names do not expose scheduling methods or constructors outside the approved catalog.
	/// </summary>
	[TestMethod]
	public void AsyncTaskNamesPreserveMemberRestrictions()
	{
		var resolver = new TypeLibraryScriptResolver( context.TypeLibrary );
		Assert.AreEqual( typeof( Task ), resolver.ResolveTypeFallback( "Task", Breen.ResolveFilter.AnyType ) );
		Assert.AreEqual( typeof( Task ), resolver.ResolveType( "System.Threading.Tasks.Task" ) );
		Assert.AreEqual( typeof( Task<> ), resolver.ResolveTypeFallback( "Task`1", Breen.ResolveFilter.AnyType ) );
		Assert.AreEqual( typeof( Task<> ), resolver.ResolveType( "System.Threading.Tasks.Task`1" ) );

		foreach ( var type in new[] { typeof( Task ), typeof( Task<> ), typeof( Task<int> ) } )
		{
			var members = new System.Collections.Generic.List<MemberInfo>();
			resolver.GetMembers( type, members );
			Assert.IsFalse( members.Any( member => member is ConstructorInfo || member.Name is "Run" or "Start" or "Wait" ), type.ToString() );
			Assert.IsTrue( members.Any( member => member.Name == nameof( Task.IsCompleted ) ), type.ToString() );
		}
	}

	/// <summary>
	/// Registering tasks for observation does not let scripts construct unscheduled native work.
	/// </summary>
	[TestMethod]
	[DataRow( "return new Task(() => {});" )]
	[DataRow( "return new Task<int>(() => 42);" )]
	public void TaskConstructionRequiresApproval( string source )
	{
		var script = context.Scripting.CreateScript( source );

		Assert.IsFalse( script.Compile(), source );
		Assert.IsNotNull( script.LastError );
	}

	/// <summary>
	/// Explicitly approved constructors and ordinary generic collection constructors remain usable.
	/// </summary>
	[TestMethod]
	[DataRow( "return new Exception(\"expected\").Message == \"expected\";" )]
	[DataRow( "return new AggregateException(new Exception(\"expected\")).GetBaseException().Message == \"expected\";" )]
	[DataRow( "return new System.Threading.CancellationToken(true).IsCancellationRequested;" )]
	[DataRow( "var source = new System.Threading.CancellationTokenSource(); source.Cancel(); var cancelled = source.Token.IsCancellationRequested; source.Dispose(); return cancelled;" )]
	[DataRow( "var values = new List<int>(); values.Add(42); return values[0] == 42;" )]
	public void ApprovedConstructorsRemainUsable( string source )
	{
		var script = context.Scripting.CreateScript( source );

		Assert.IsTrue( script.RunAndReturn<bool>(), script.LastError?.ToString() );
		Assert.IsNull( script.LastError );
	}

	/// <summary>
	/// Base constructor lookup honors the same catalog approval as direct construction.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( Array ), false )]
	[DataRow( typeof( Exception ), true )]
	public void BaseConstructorsRequireCatalogApproval( Type type, bool expected )
	{
		var members = new System.Collections.Generic.List<MemberInfo>();
		new TypeLibraryScriptResolver( context.TypeLibrary ).GetBaseMembers( type, members );

		Assert.AreEqual( expected, members.OfType<ConstructorInfo>().Any() );
	}

	static void AssertNoBreen( Type type )
	{
		Assert.AreNotEqual( "Breen", type.Assembly.GetName().Name, type.ToString() );
		if ( type.HasElementType ) AssertNoBreen( type.GetElementType() );
		if ( type.IsGenericParameter )
		{
			foreach ( var constraint in type.GetGenericParameterConstraints() ) AssertNoBreen( constraint );
		}
		else
		{
			foreach ( var argument in type.GetGenericArguments() ) AssertNoBreen( argument );
		}
	}

	[TestMethod]
	public void ForeignThreadsCannotConsumeArguments()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return Number;" );
		script.SetArgument( "Number", 42 );
		Exception failure = null;
		var thread = new System.Threading.Thread( () =>
		{
			try { script.Run(); }
			catch ( Exception exception ) { failure = exception; }
		} );
		thread.Start();
		thread.Join();
		Assert.IsInstanceOfType<InvalidOperationException>( failure );
		Assert.AreEqual( 42, script.RunAndReturn<int>() );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void WarmedCallsIncludingArgumentExpiryAllocateNothing()
	{
		var script = GlobalContext.Current.Scripting.CreateScript( "return Math.Sin(Number) * 10.0;" );
		Allocations.AssertSettles( "10,000 calls", () =>
		{
			for ( int i = 0; i < 10_000; i++ )
			{
				script.SetArgument( "Number", (double)i );
				script.RunAndReturn<double>();
			}
		} );
		Assert.IsNull( script.LastError );
	}
}
