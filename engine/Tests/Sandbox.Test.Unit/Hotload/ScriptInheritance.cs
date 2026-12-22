using CompilingTests;
using Sandbox.Internal;
using System.Collections.Generic;
using System.Reflection;

namespace HotloadTests;

/// <summary>
/// A package rebind must grant exactly the same protected members as normal registration.
/// </summary>
[TestClass, DoNotParallelize]
public class ScriptInheritance
{
	/// <summary>
	/// The engine owns the generic definition. The package supplies its type argument.
	/// An inherited property also loses its private setter on the first derived class.
	/// </summary>
	[TestMethod]
	[DataRow( "PostProcessPass", "GetWeighted" )]
	[DataRow( "DerivedPass", "GetWeighted" )]
	[DataRow( "LengthTool", "SnapGrid" )]
	public async Task IncomingBaseMemberMatchesPublishedCatalog( string name, string memberName )
	{
		using var compiler = new InMemoryCompiler( "ScriptInheritance" );
		compiler.Compiler.AddReference( "Sandbox.Engine" );
		compiler.WriteSources( new Dictionary<string, string>
		{
			["Base.cs"] = """
				public abstract class PostProcessPass : Sandbox.BasePostProcess<PostProcessPass> { }
				public abstract class DerivedPass : PostProcessPass { }
				public class ToolMode { protected int SnapGrid { get; private set; } }
				public class ConstraintTool : ToolMode { }
				public class LengthTool : ConstraintTool { }
				"""
		} );
		var assembly = (await compiler.BuildAsync()).Assembly;
		var type = assembly.GetType( name );

		var library = new TypeLibrary();
		try
		{
			library.AddIntrinsicTypes();
			library.AddAssembly( typeof( Vector3 ).Assembly, false );
			library.AddAssembly( typeof( Component ).Assembly, false );
			var resolver = new TypeLibraryScriptResolver( library ) { IncomingAssemblies = [assembly] };

			MemberInfo Resolve()
			{
				var members = new List<MemberInfo>();
				resolver.GetBaseMembers( type, members );
				return members.Single( x => x.Name == memberName );
			}

			var incoming = Resolve();
			library.AddAssembly( assembly, true );
			resolver.IncomingAssemblies = [];
			var published = Resolve();

			Assert.AreEqual( published, incoming, $"Staged on {incoming.ReflectedType}, published on {published.ReflectedType}" );
			if ( incoming is PropertyInfo property )
				Assert.IsNull( property.SetMethod );
		}
		finally
		{
			library.Dispose();
		}
	}
}
