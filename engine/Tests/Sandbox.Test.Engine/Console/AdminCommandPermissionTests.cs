using System.Collections.Generic;
using System.Reflection;
using Sandbox.Network;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class AdminCommandPermissionTests
{
	static int runs;

	[ConCmd( "admin_permission_test", ConVarFlags.Admin )]
	static void AdminPermissionTest() => runs++;

	sealed class ClaimsConnection : Connection
	{
		readonly HashSet<string> claims;
		public ClaimsConnection( params string[] claims ) => this.claims = new HashSet<string>( claims );
		public override bool IsHost => false;
		public override bool HasPermission( string permission ) => claims.Contains( permission );
		internal override void InternalSend( NetPacket packet, NetFlags flags ) { }
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}

	static bool RunsFor( Connection caller )
	{
		var method = typeof( AdminCommandPermissionTests ).GetMethod( nameof( AdminPermissionTest ), BindingFlags.Static | BindingFlags.NonPublic );
		var command = new ManagedCommand( typeof( AdminCommandPermissionTests ).Assembly, method, method.GetCustomAttribute<ConCmdAttribute>() );

		var before = runs;
		var previous = Command.Caller;
		Command.Caller = caller;

		try
		{
			command.Run( "" );
		}
		finally
		{
			Command.Caller = previous;
		}

		return runs > before;
	}

	[TestMethod]
	public void RefusedWithoutClaims() => Assert.IsFalse( RunsFor( new ClaimsConnection() ) );

	[TestMethod]
	public void RefusedWithAnUnrelatedClaim() => Assert.IsFalse( RunsFor( new ClaimsConnection( "kick" ) ) );

	[TestMethod]
	public void AllowedWithTheCommandsClaim() => Assert.IsTrue( RunsFor( new ClaimsConnection( "admin_permission_test" ) ) );

	[TestMethod]
	public void AllowedWithTheAdminClaim() => Assert.IsTrue( RunsFor( new ClaimsConnection( "admin" ) ) );
}
