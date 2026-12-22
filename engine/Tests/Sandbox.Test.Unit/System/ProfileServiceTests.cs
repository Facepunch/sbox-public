using Sandbox.Diagnostics;

namespace SystemTests;

[TestClass]
public class ProfileServiceTests
{
	[TestMethod]
	public void LoadingTheEngineAssemblyDoesNotBindNativeProfiling()
	{
		Assert.IsTrue( Application.IsUnitTest );
		Assert.IsFalse( ProfileServices.ScopesActive );
		Assert.IsFalse( ProfileServices.IsRecording() );
		Assert.AreEqual( 0u, ProfileServices.RegisterScope( "managed-only", "", 0 ) );
		Assert.AreEqual( 0ul, ProfileServices.Begin( 1, 0 ) );
		Assert.IsFalse( ProfileServices.AttachThread() );
		using var scope = new ProfileScope( "managed-only" ).Start();
		using var oneOff = ProfileScope.Open( "managed-only-once" );
	}
}
