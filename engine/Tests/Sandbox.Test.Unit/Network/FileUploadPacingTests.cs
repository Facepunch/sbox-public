using Sandbox.Internal;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
[DoNotParallelize]
public class FileUploadPacingTests
{
	private sealed class PacedStubConnection : Connection
	{
		public int RateLimitBytes { get; set; }

		internal override int FileUploadRateBytes => RateLimitBytes;

		internal override void InternalSend( NetPacket packet, NetFlags flags ) { }
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}

	[TestMethod]
	public void FileUploadPacingClampsSdrConnectionWithoutStarvingSiblings()
	{
		var system = new NetworkSystem( "sdr-pacing-test", new TypeLibrary() );
		var sdrClient = new PacedStubConnection { System = system, RateLimitBytes = 1024 * 1024 };
		var directClient = new PacedStubConnection { System = system, RateLimitBytes = 5120 * 1024 };
		const int partSize = 4 * 1024 * 1024;

		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 8192;

			// First 4 MiB part succeeds immediately: charges 0.5s globally and 4.0s on the 1 MiB/s SDR connection.
			Assert.AreEqual( 0.0, sdrClient.FileUploadDelay( 10.0, partSize ) );

			// At t=10.5s the 8 MiB/s global budget is clear, but the SDR connection must still wait 3.5s.
			Assert.AreEqual( 3.5, sdrClient.FileUploadDelay( 10.5, partSize ), 1e-6 );

			// Checking the SDR connection did not charge the global budget, so a direct client can send immediately.
			Assert.AreEqual( 0.0, directClient.FileUploadDelay( 10.5, partSize ) );

			// Once 4.0s have elapsed since its first part, the SDR connection can send again.
			Assert.AreEqual( 0.0, sdrClient.FileUploadDelay( 14.0, partSize ) );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}

	[TestMethod]
	public void FileUploadPacingRespectsTighterGlobalRateLimit()
	{
		var system = new NetworkSystem( "global-limit-test", new TypeLibrary() );
		var sdrClient = new PacedStubConnection { System = system, RateLimitBytes = 1024 * 1024 };
		const int chunk = 1024 * 1024;

		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			// Global limit (512 KiB/s) is tighter than SDR connection rate (1024 KiB/s).
			NetworkSystem.FileUploadKiB = 512;

			Assert.AreEqual( 0.0, sdrClient.FileUploadDelay( 10.0, chunk ) );
			Assert.AreEqual( 1.0, sdrClient.FileUploadDelay( 11.0, chunk ), 1e-6 );
			Assert.AreEqual( 0.0, sdrClient.FileUploadDelay( 12.0, chunk ) );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}

	[TestMethod]
	public void FileUploadPacingKeepsExistingDebtWhenRouteDowngradesToSdr()
	{
		var system = new NetworkSystem( "route-downgrade-test", new TypeLibrary() );
		var client = new PacedStubConnection { System = system, RateLimitBytes = 5120 * 1024 };
		const int partSize = 4 * 1024 * 1024;

		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 8192;

			// 4 MiB at 5 MiB/s -> 0.8s per-connection debt (ready at 10.8s).
			Assert.AreEqual( 0.0, client.FileUploadDelay( 10.0, partSize ) );

			// Route switches to 1 MiB/s SDR while 0.4s of debt remains; debt is preserved instead of cleared.
			client.RateLimitBytes = 1024 * 1024;
			Assert.AreEqual( 0.4, client.FileUploadDelay( 10.4, partSize ), 1e-6 );

			// Next part at 10.8s is charged at the new 1 MiB/s SDR rate (4.0s).
			Assert.AreEqual( 0.0, client.FileUploadDelay( 10.8, partSize ) );
			Assert.AreEqual( 4.0, client.FileUploadDelay( 10.8, partSize ), 1e-6 );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}

	[TestMethod]
	public void FileUploadPacingFallsBackToGlobalLimitWhenConnectionRateIsZero()
	{
		var system = new NetworkSystem( "zero-rate-test", new TypeLibrary() );
		var client = new PacedStubConnection { System = system, RateLimitBytes = 0 };
		const int partSize = 4 * 1024 * 1024;

		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 8192;

			// With connection rate == 0, only the 8 MiB/s global budget applies (0.5s per 4 MiB part).
			Assert.AreEqual( 0.0, client.FileUploadDelay( 10.0, partSize ) );
			Assert.AreEqual( 0.25, client.FileUploadDelay( 10.25, partSize ), 1e-6 );
			Assert.AreEqual( 0.0, client.FileUploadDelay( 10.5, partSize ) );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}
}
