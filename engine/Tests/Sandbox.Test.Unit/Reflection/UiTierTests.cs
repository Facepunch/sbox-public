using System.Linq;
using Sandbox.UI;
using Sandbox.Engine;

namespace ReflectionTests;

[TestClass]
public class UiTierTests
{
	[TestMethod]
	public void PanelsAndPaintingDoNotReferenceTheSceneAssembly()
	{
		var assembly = typeof( Panel ).Assembly;
		Assert.AreEqual( "Sandbox.UI", assembly.GetName().Name );
		Assert.AreSame( assembly, typeof( RootPanel ).Assembly );
		Assert.AreSame( assembly, typeof( Label ).Assembly );
		Assert.AreSame( assembly, typeof( Painter ).Assembly );
		Assert.AreSame( assembly, typeof( TextRendering ).Assembly );
		Assert.AreSame( assembly, typeof( Sandbox.Rendering.PaintCommandList ).Assembly );
		Assert.IsFalse( assembly.GetReferencedAssemblies().Any( x => x.Name is "Sandbox.Engine" or "Sandbox.Navigation" ) );
		Assert.IsNull( typeof( Panel ).GetProperty( "GameObject" ) );
		Assert.IsNull( typeof( Panel ).GetProperty( "Scene" ) );
	}

	[TestMethod]
	public void HotloadSearchesTheMovedUiAndResourceStatics()
	{
		var hotload = new Hotload();
		hotload.AddDefaultWatchAssemblies();
		Assert.IsTrue( hotload.WatchedAssemblies.Contains( typeof( Panel ).Assembly ) );
		Assert.IsTrue( hotload.WatchedAssemblies.Contains( typeof( Editor.PanelWindow ).Assembly ) );
		Assert.IsTrue( hotload.WatchedAssemblies.Contains( typeof( Resource ).Assembly ) );
	}

	[TestMethod]
	public void SandboxedPanelsCanUseTheSceneExtensionsAndPaintContract()
	{
		var result = CompilingTests.CodeAccess.CodeAccessGate.Verify( """
			using Sandbox;
			using Sandbox.UI;
			using Sandbox.Rendering;
			public sealed class PanelProbe : Panel, IPanelDraw
			{
				public GameObject Owner => this.GameObject;
				public Scene OwnerScene => this.Scene;
				void IPanelDraw.Draw( PaintCommandList commands )
				{
					commands.Attributes.SetCombo( "D_BLENDMODE", BlendMode.Normal );
					using var painter = Painter.Begin( commands );
				}
			}
			""" );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}
}
