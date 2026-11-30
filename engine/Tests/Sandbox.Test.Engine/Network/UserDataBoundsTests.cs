using Sandbox.Engine;
using Sandbox.Network;

namespace NetworkTests;

/// <summary>
/// The host replicates every client's user data to all peers, so an oversized value has to stop at the host.
/// </summary>
[TestClass, DoNotParallelize]
public class UserDataBoundsTests
{
	const string Name = "user_data_bounds_test_value";
	const string KeptName = "user_data_bounds_test_kept";

	[TestInitialize]
	public void Initialize()
	{
		ConVarSystem.Members.Add( Name, new Command { Name = Name, IsUserInfo = true } );
		ConVarSystem.Members.Add( KeptName, new Command { Name = KeptName, IsUserInfo = true } );
	}

	[TestCleanup]
	public void Cleanup()
	{
		ConVarSystem.Members.Remove( Name );
		ConVarSystem.Members.Remove( KeptName );
	}

	[TestMethod]
	public void UserInfoConVarWithinTheLimitIsAccepted()
	{
		Assert.IsTrue( ConnectionInfo.IsValidUserData( Name, new string( 'a', ConnectionInfo.MaxUserDataLength ) ) );
	}

	[TestMethod]
	public void OversizedValueIsRejected()
	{
		Assert.IsFalse( ConnectionInfo.IsValidUserData( Name, new string( 'a', ConnectionInfo.MaxUserDataLength + 1 ) ) );
	}

	[TestMethod]
	public void KeyThatIsNotAUserInfoConVarIsRejected()
	{
		Assert.IsFalse( ConnectionInfo.IsValidUserData( "user_data_bounds_test_unknown", "small" ) );
	}

	[TestMethod]
	public void HandshakeDropsOversizedValuesAndKeepsTheRest()
	{
		var info = new ConnectionInfo( null );
		info.Update( new UserInfo
		{
			Name = new string( 'n', ConnectionInfo.MaxNameLength + 10 ),
			UserData = new()
			{
				[Name] = new string( 'a', ConnectionInfo.MaxUserDataLength + 1 ),
				["user_data_bounds_test_unknown"] = "small",
				[KeptName] = "kept",
			}
		} );

		Assert.AreEqual( ConnectionInfo.MaxNameLength, info.Name.Length );
		Assert.AreEqual( 1, info.UserData.Count );
		Assert.AreEqual( "kept", info.UserData[KeptName] );
	}
}
