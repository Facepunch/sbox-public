using Sandbox.Engine;
using Sandbox.UI;

namespace UITests;

[TestClass, DoNotParallelize]
public class PanelHostTests
{
	[TestMethod]
	public void FullEngineInstallsSceneServices()
	{
		Assert.IsNotNull( GlobalContext.Current );
		Assert.IsInstanceOfType<EnginePanelSceneServices>( PanelHost.SceneServices );
	}

	[TestMethod]
	public void PanelSoundsAreOptionalAndHostOwned()
	{
		var saved = PanelHost.SceneServices;
		var panel = new Panel();
		try
		{
			PanelHost.SceneServices = null;
			panel.PlaySound( "ui.navigate.forward" );

			var host = new RecordingHost();
			PanelHost.SceneServices = host;
			panel.PlaySound( null );
			panel.PlaySound( "" );
			Assert.AreEqual( 0, host.Calls );
			panel.PlaySound( "ui.navigate.forward" );
			Assert.AreEqual( 1, host.Calls );
			Assert.AreSame( panel, host.Panel );
			Assert.AreEqual( "ui.navigate.forward", host.Sound );
		}
		finally
		{
			PanelHost.SceneServices = saved;
			panel.Delete( true );
		}
	}

	sealed class RecordingHost : IPanelSceneServices
	{
		internal int Calls;
		internal Panel Panel;
		internal string Sound;
		public void BeforeRender() { }
		public void PlaySound( Panel panel, string sound )
		{
			Calls++;
			Panel = panel;
			Sound = sound;
		}
	}
}
