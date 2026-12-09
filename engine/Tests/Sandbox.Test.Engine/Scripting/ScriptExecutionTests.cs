using Sandbox.Engine;
using Sandbox.Internal;

namespace ScriptingTests;

[TestClass, DoNotParallelize]
public class ScriptExecutionTests
{
	/// <summary>
	/// Addons compiled against the old API call the integer overload even when they omitted the optional argument.
	/// </summary>
	[TestMethod]
	public void LegacyRunSignaturesExecuteWithTheRuntimeLoopGuard()
	{
		var previous = GlobalContext.Current;
		try
		{
			var types = new TypeLibrary();
			types.AddIntrinsicTypes();
			GlobalContext.Current = new GlobalContext { TypeLibrary = types };
			var scripts = GlobalContext.Current.Scripting;

#pragma warning disable CS0618 // Exercise the exact signatures referenced by previously compiled addons.
			var direct = scripts.CreateScript( "return 42;" );
			Assert.IsTrue( direct.Run( 1 ) );
			Assert.AreEqual( 42, direct.RunAndReturn<int>( 1 ) );

			var single = scripts.CreateScript( "return x;" ).With( "x", 42 );
			Assert.IsTrue( single.Run( 1 ) );
			Assert.AreEqual( 42, single.RunAndReturn<int>( 1 ) );

			var chained = scripts.CreateScript( "return x + y;" ).With( "x", 40 ).With( "y", 2 );
			Assert.IsTrue( chained.Run( 1 ) );
			Assert.AreEqual( 42, chained.RunAndReturn<int>( 1 ) );
#pragma warning restore CS0618
		}
		finally
		{
			GlobalContext.Current = previous;
		}
	}

	[TestMethod, Timeout( 10000 )]
	public void LargeFiniteLoopSucceedsAndInfiniteLoopIsStopped()
	{
		var previous = GlobalContext.Current;
		try
		{
			var types = new TypeLibrary();
			types.AddIntrinsicTypes();
			GlobalContext.Current = new GlobalContext { TypeLibrary = types };
			var finite = GlobalContext.Current.Scripting.CreateScript( "var count = 0; for (var i = 0; i < 100000; i++) count++; return count;" );
			Assert.AreEqual( 100000, finite.RunAndReturn<int>() );
			Assert.IsNull( finite.LastError );
			var infinite = GlobalContext.Current.Scripting.CreateScript( "while (true) { }" );
			Assert.IsFalse( infinite.Run() );
			Assert.AreEqual( "SCR_LOOP", infinite.LastError?.Code );
		}
		finally
		{
			GlobalContext.Current = previous;
		}
	}
}
