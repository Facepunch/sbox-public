using Editor;
using System.IO;

namespace Tools;

[TestClass]
[DoNotParallelize]
public class EditorRestartDeferralTests
{
	[TestMethod]
	public void QuitToLauncherDefersSpawnUntilPostShutdown()
	{
		var previousWantsExit = Sandbox.Application.WantsExit;
		EditorUtility.CancelRestart();
		try
		{
			Sandbox.Application.WantsExit = false;

			EditorUtility.Quit( toLauncher: true );

			Assert.IsTrue( Sandbox.Application.WantsExit );
			Assert.IsNotNull( EditorUtility.PendingRestart );
			Assert.AreEqual(
				"sbox-launcher",
				Path.GetFileNameWithoutExtension( EditorUtility.PendingRestart.FileName ) );

			// A plain Quit(false) (e.g. from EditorMainWindow.OnDestroyed during shutdown)
			// must not clear an already-queued restart or launcher target.
			EditorUtility.Quit( toLauncher: false );
			Assert.IsNotNull( EditorUtility.PendingRestart );

			// Taking the queued restart hands it off exactly once.
			var first = EditorUtility.TakePendingRestart();
			Assert.IsNotNull( first );
			Assert.IsNull( EditorUtility.PendingRestart );
			Assert.IsNull( EditorUtility.TakePendingRestart() );
		}
		finally
		{
			EditorUtility.CancelRestart();
			Sandbox.Application.WantsExit = previousWantsExit;
		}
	}

	[TestMethod]
	public void CancelRestartClearsPendingLaunch()
	{
		var previousWantsExit = Sandbox.Application.WantsExit;
		EditorUtility.CancelRestart();
		try
		{
			EditorUtility.Quit( toLauncher: true );
			Assert.IsNotNull( EditorUtility.PendingRestart );

			EditorUtility.CancelRestart();
			Assert.IsNull( EditorUtility.PendingRestart );

			// RestartIfRequested must be a no-op once cancelled.
			EditorUtility.RestartIfRequested();
			Assert.IsNull( EditorUtility.PendingRestart );
		}
		finally
		{
			EditorUtility.CancelRestart();
			Sandbox.Application.WantsExit = previousWantsExit;
		}
	}
}
