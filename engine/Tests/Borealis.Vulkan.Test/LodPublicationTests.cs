using Borealis.Backend;

namespace BorealisVulkanTests;

/// <summary>
/// A draw's fragment records (<see cref="GpuDrivenTables.FragmentsOf"/>) ask for its generated LODs to be published on the
/// first colour request for them, made or found: once, whether a depth request made the records first, a colour request
/// did, or several colour requests come at once.
/// </summary>
[TestClass]
public class LodPublicationTests : GpuTest
{
	static uint Fragments( GpuDrivenTables tables, object owner, Action<int> colour, int count = 1 ) =>
		tables.FragmentsOf( owner, 1, 2, 3, 0, count, 0, static ( _, _ ) => { }, requestColorLods: colour );

	[TestMethod]
	public void DepthFirstThenColourPublishesOnce()
	{
		using var tables = new GpuDrivenTables( Device );
		var owner = new object();
		var published = 0;
		var first = Fragments( tables, owner, null );
		Assert.AreEqual( first, Fragments( tables, owner, _ => published++ ), "the depth request's records" );
		Assert.AreEqual( 1, published, "the colour request after depth publishes" );
		Fragments( tables, owner, _ => published++ );
		Fragments( tables, owner, null );
		Assert.AreEqual( 1, published, "and only it" );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ColourFirstPublishesOnce()
	{
		using var tables = new GpuDrivenTables( Device );
		var owner = new object();
		var published = 0;
		var first = Fragments( tables, owner, _ => published++ );
		Assert.AreEqual( 1, published );
		Assert.AreEqual( first, Fragments( tables, owner, null ) );
		Assert.AreEqual( first, Fragments( tables, owner, _ => published++ ) );
		Assert.AreEqual( 1, published, "a later colour request finds them published" );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ConcurrentColourRequestsPublishOnce()
	{
		using var tables = new GpuDrivenTables( Device );
		for ( int round = 0; round < 50; round++ )
		{
			var owner = new object();
			var published = 0;
			var firsts = new System.Collections.Concurrent.ConcurrentBag<uint>();
			using var start = new System.Threading.Barrier( 8 );
			var threads = Enumerable.Range( 0, 8 ).Select( i => new System.Threading.Thread( () =>
			{
				start.SignalAndWait();
				firsts.Add( Fragments( tables, owner, i % 2 == 0 ? _ => System.Threading.Interlocked.Increment( ref published ) : null ) );
			} ) ).ToList();
			threads.ForEach( t => t.Start() );
			threads.ForEach( t => t.Join() );
			Assert.AreEqual( 1, published, $"round {round}: published once" );
			Assert.AreEqual( 1, firsts.Distinct().Count(), $"round {round}: one set of records" );
		}

		Device.WaitIdle();
	}
}
