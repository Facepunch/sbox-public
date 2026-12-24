using Sandbox.DataModel;

namespace NetSim;

[TestClass]
public class LocalProjectJoinTests
{
	Package _previous;

	[TestInitialize]
	public void Init()
	{
		ThreadSafe.MarkMainThread();
		_previous = Application.GamePackage;
	}

	[TestCleanup]
	public void Cleanup() => Application.GamePackage = _previous;

	/// <summary>
	/// A dedicated server can run a project that isn't published. Clients have to know, or they look for it on the backend and give up.
	/// </summary>
	[TestMethod]
	public void ClientsKnowTheGameComesFromTheHost()
	{
		var project = new Project( (System.IO.DirectoryInfo)null ) { Config = new ProjectConfig { Org = "local", Ident = "mygame", Type = "game" } };
		using var cleanup = new Sandbox.Utility.DisposeAction( project.Dispose );
		Application.GamePackage = new LocalPackage( project ) { Org = new Package.Organization { Ident = "local" }, Ident = "mygame" };

		using var sim = new NetSimulation();
		sim.Host.System.IsDeveloperHost = false;

		Assert.IsTrue( sim.Join().System.IsDeveloperHost );
	}

	[TestMethod]
	public void PublishedGamesComeFromTheBackend()
	{
		Application.GamePackage = null;

		using var sim = new NetSimulation();
		sim.Host.System.IsDeveloperHost = false;

		Assert.IsFalse( sim.Join().System.IsDeveloperHost );
	}
}
