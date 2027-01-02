using System.Linq;
using Sandbox.Network;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class HelpCommandTests
{
	static readonly Command[] commands =
	[
		new Command { Name = "help_test_client", IsConCommand = true, Help = "client command" },
		new Command { Name = "help_test_server", IsConCommand = true, IsServer = true, Help = "server command" },
		new Command { Name = "help_test_admin", IsConCommand = true, IsAdmin = true, Help = "admin command" },
		new Command { Name = "help_test_hidden", IsConCommand = true, IsServer = true, IsHidden = true },
		new Command { Name = "help_test_cheat", IsConCommand = true, IsServer = true, IsCheat = true },
		new Command { Name = "help_test_variable", Value = "1" },
	];

	sealed class RemoteConnection : Connection
	{
		public override bool IsHost => false;
		internal override void InternalSend( NetPacket packet, NetFlags flags ) { }
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}

	[TestInitialize]
	public void Initialize()
	{
		foreach ( var c in commands ) ConVarSystem.Members.Add( c.Name, c );
	}

	[TestCleanup]
	public void Cleanup()
	{
		foreach ( var c in commands ) ConVarSystem.Members.Remove( c.Name );
	}

	static string[] Listed( Connection caller ) => ConVarSystem.HelpCommands( caller, "help_test_" ).Select( x => x.Name ).ToArray();

	[TestMethod]
	public void HostOrOfflineListsEveryVisibleCommand()
	{
		CollectionAssert.AreEqual( new[] { "help_test_admin", "help_test_client", "help_test_server" }, Listed( null ) );
	}

	[TestMethod]
	public void RemoteClientOnlySeesServerCommandsItCanRun()
	{
		CollectionAssert.AreEqual( new[] { "help_test_server" }, Listed( new RemoteConnection() ) );
	}
}
