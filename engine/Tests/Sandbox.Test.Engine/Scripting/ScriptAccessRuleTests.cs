using Sandbox.Engine;
using Sandbox.Internal;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace ScriptingTests;

/// <summary>
/// Scripts reach no more than compiled game code: no member its access rules deny, no base class or override it can't have.
/// </summary>
[TestClass, DoNotParallelize]
public class ScriptAccessRuleTests
{
	private GlobalContext previous;
	private GlobalContext previousGame;

	[TestInitialize]
	public void Initialize()
	{
		previous = GlobalContext.Current;
		previousGame = GlobalContext.Game;
		GlobalContext.Current = GlobalContext.Game = new GlobalContext { TypeLibrary = SharedTypeLibrary.ScriptingWithSystemAndTests };
	}

	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current.Shutdown();
		GlobalContext.Current = previous;
		GlobalContext.Game = previousGame;
	}

	/// <summary>
	/// The runtime keeps Concat's and SelectMany's pooled arrays to itself and OfType's selector on elements it type
	/// tested, so the access rules leave them open and scripts name them directly, as compiled code does.
	/// </summary>
	[TestMethod]
	[DataRow( "return System.Linq.Enumerable.Concat(new byte[1], new byte[1]).Count();", 2 )]
	[DataRow( "return System.Linq.Enumerable.SelectMany(new List<byte[]> { new byte[1] }, x => x).Count();", 1 )]
	[DataRow( "return System.Linq.Enumerable.OfType<string>(new object[] { \"a\" }).Count();", 1 )]
	public void RuntimeGuardedEnumerableMembersAreOpen( string source, int expected )
	{
		var script = Game.Scripting.CreateScript( source );
		var result = script.RunAndReturn<int>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.AreEqual( expected, result );
	}

	/// <summary>
	/// Ordinary LINQ keeps working.
	/// </summary>
	[TestMethod]
	public void ScriptsUseLinq()
	{
		var script = Game.Scripting.CreateScript( """
			var values = new List<int> { 3, 1, 2 };
			var ordered = values.Where(x => x > 0).Select(x => x * 2).OrderBy(x => x).ToList();
			var joined = new[] { 1, 2 }.Concat(values).ToArray();
			var flat = new List<int[]> { new[] { 1 }, new[] { 2, 3 } }.SelectMany(x => x).Sum();
			var strings = new object[] { "a", 1, "b" }.OfType<string>().Count();
			var pairs = new List<int[]> { new[] { 1, 2 } }.SelectMany(x => x, (x, y) => x.Length + y).Sum();
			return ordered[0] == 2 && ordered[2] == 6 && joined.Length == 5 && flat == 6 && strings == 2 && pairs == 7;
			""" );
		var result = script.RunAndReturn<bool>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.IsTrue( result );
	}

	/// <summary>
	/// Every member a script can bind passes the rules compiled code is checked against.
	/// </summary>
	[TestMethod]
	public void CatalogHoldsNoDeniedMember()
	{
		var library = SharedTypeLibrary.ScriptingWithSystem;
		var resolver = new TypeLibraryScriptResolver( library );
		var denied = new List<string>();
		foreach ( var type in CatalogTypes( library ) )
		{
			var members = new List<MemberInfo>();
			resolver.GetMembers( type, members );
			resolver.GetBaseMembers( type, members );
			denied.AddRange( members.Where( TypeLibraryScriptResolver.IsDenied ).Select( x => $"{x.DeclaringType}.{x}" ) );
		}

		Assert.AreEqual( 0, denied.Count, string.Join( "\n", denied.Distinct() ) );
	}

	/// <summary>
	/// A script class derives only from what compiled code could, and never where it could override a slot compiled code can't.
	/// </summary>
	[TestMethod]
	public void ScriptsDeriveOnlyFromWhatCompiledCodeCan()
	{
		var resolver = new TypeLibraryScriptResolver( Game.TypeLibrary );
		var derivable = new List<string>();
		foreach ( var type in CatalogTypes( Game.TypeLibrary ).Where( x => x.IsClass && !x.IsSealed && !TypeLibraryScriptResolver.IsDerivable( x ) ) )
		{
			var members = new List<MemberInfo>();
			resolver.GetBaseMembers( type, members );
			if ( members.Count > 0 )
			{
				derivable.Add( type.FullName );
			}
		}

		Assert.AreEqual( 0, derivable.Count, string.Join( "\n", derivable ) );
	}

	/// <summary>
	/// Package code can derive from a stream or reader but can't override the overloads the framework hands its pooled arrays to.
	/// </summary>
	[TestMethod]
	[DataRow( "class S : ScriptingTests.PackageStream { public override int Read(byte[] buffer, int offset, int count) => 0; } return new S() != null;" )]
	[DataRow( "class S : ScriptingTests.PackageStream { public override void Write(byte[] buffer, int offset, int count) { } } return new S() != null;" )]
	[DataRow( "class R : ScriptingTests.PackageReader { public override int Read(char[] buffer, int index, int count) => 0; } return new R() != null;" )]
	public void ScriptsCannotOverrideWhereCompiledCodeCannot( string source )
	{
		var script = Game.Scripting.CreateScript( source );
		Assert.IsFalse( script.Run(), source );
		Assert.IsNotNull( script.LastError );
	}

	/// <summary>
	/// Framework classes compiled code may derive from stay open to scripts.
	/// </summary>
	[TestMethod]
	[DataRow( "class R : Random { public override int Next() => 4; } return new R().Next() == 4;" )]
	[DataRow( "class R : ScriptingTests.PackageRandom { public override int Next() => 4; } return new R().Next() == 4;" )]
	[DataRow( "class E : Exception { } return new E() is Exception;" )]
	[DataRow( "class L : List<int> { } var l = new L(); l.Add(1); return l.Count == 1;" )]
	public void ScriptsDeriveFromReviewedFrameworkClasses( string source )
	{
		var script = Game.Scripting.CreateScript( source );
		var result = script.RunAndReturn<bool>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.IsTrue( result );
	}

	private static IEnumerable<Type> CatalogTypes( TypeLibrary library )
	{
		IEnumerable<Type> types = library.GetTypes().Select( x => x.TargetType );
		types = types.Concat( [typeof( Enumerable ), typeof( MathX ), typeof( SandboxGameExtensions ),
			typeof( System.Collections.Generic.CollectionExtensions ), typeof( MemoryExtensions ), typeof( System.Text.Json.JsonSerializer ),
			typeof( System.Net.Http.Json.HttpContentJsonExtensions ), typeof( List<int> ), typeof( Dictionary<string, int> ), typeof( HashSet<int> ),
			typeof( IEnumerable<int> ), typeof( Task<int> ), typeof( System.IO.MemoryStream ), typeof( System.IO.Stream ), typeof( System.Random )] ).Concat( ScriptFrameworkApi.Types );
		return types.Where( x => !x.ContainsGenericParameters ).Distinct();
	}
}

public class PackageStream : System.IO.MemoryStream
{
}

public class PackageReader : System.IO.StringReader
{
	public PackageReader() : base( "" )
	{
	}
}

public class PackageRandom : System.Random
{
}
