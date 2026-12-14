using System;
using System.Collections.Generic;
using System.Reflection;

namespace ReflectionTests;

[TestClass]
public class DesktopTierTests
{
	[DataTestMethod]
	[DataRow( "Sandbox.Graphics" )]
	[DataRow( "Sandbox.UI" )]
	[DataRow( "Sandbox.Desktop" )]
	[DataRow( "Sandbox.Projects" )]
	public void CompleteDependencyGraphExcludesGameAndEditorRuntime( string root )
	{
		var forbidden = new HashSet<string>( StringComparer.OrdinalIgnoreCase )
		{
			"Sandbox.Engine", "Sandbox.AppSystem", "Sandbox.Tools", "Sandbox.Navigation",
			"Sandbox.Compiling", "Sandbox.Services", "Refit", "protobuf-net", "protobuf-net.Core", "Sandbox.Hotload", "Sandbox.Rendering", "Sandbox.GameInstance", "Sandbox.Menu",
			"Borealis", "Borealis.Backend", "Borealis.Source2", "Borealis.Slang", "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"
		};
		if ( root is "Sandbox.Graphics" or "Sandbox.Projects" ) forbidden.Add( "Sandbox.UI" );
		if ( root != "Sandbox.Desktop" ) forbidden.Add( "Sandbox.Desktop" );

		var visited = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var pending = new Queue<(Assembly Assembly, string Route)>();
		pending.Enqueue( (Assembly.Load( root ), root) );
		while ( pending.TryDequeue( out var item ) )
		{
			if ( !visited.Add( item.Assembly.GetName().Name ) ) continue;
			foreach ( var reference in item.Assembly.GetReferencedAssemblies() )
			{
				var route = $"{item.Route} -> {reference.Name}";
				Assert.IsFalse( forbidden.Contains( reference.Name ) || reference.Name.StartsWith( "Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase ), $"Desktop dependency crossed into a higher tier: {route}" );
				if ( !visited.Contains( reference.Name ) ) pending.Enqueue( (Assembly.Load( reference ), route) );
			}
		}
		Assert.IsTrue( visited.Contains( "Sandbox.System" ), "The graph walk must include transitive dependencies." );
	}

	[TestMethod]
	public void DesktopHostCannotReplaceEngineTaskServices()
	{
		var current = Sandbox.Tasks.TaskServices.Current;
		var setCurrent = Sandbox.Tasks.TaskServices.SetCurrent;
		var source = Sandbox.Tasks.TaskServices.Source;
		Assert.IsTrue( Sandbox.Tasks.TaskServices.EngineHostBound );
		Assert.ThrowsException<InvalidOperationException>( () => new DesktopApplication().Run() );
		Assert.AreSame( current, Sandbox.Tasks.TaskServices.Current );
		Assert.AreSame( setCurrent, Sandbox.Tasks.TaskServices.SetCurrent );
		Assert.AreSame( source, Sandbox.Tasks.TaskServices.Source );
		Assert.IsNull( DesktopApplication.Current );
	}

	[TestMethod]
	public void WindowAndProjectContractsLiveBelowTheEngine()
	{
		Assert.AreEqual( "Sandbox.Desktop", typeof( Editor.PanelWindow ).Assembly.GetName().Name );
		Assert.AreSame( typeof( Editor.PanelWindow ).Assembly, typeof( Editor.FolderSelector ).Assembly );
		Assert.AreEqual( "Sandbox.Projects", typeof( ProjectDocument ).Assembly.GetName().Name );
		Assert.AreSame( typeof( ProjectDocument ).Assembly, typeof( Sandbox.DataModel.ProjectConfig ).Assembly );
		Assert.AreSame( typeof( ProjectDocument ).Assembly, typeof( Sandbox.DataModel.ProjectAISettings ).Assembly );
	}
}
