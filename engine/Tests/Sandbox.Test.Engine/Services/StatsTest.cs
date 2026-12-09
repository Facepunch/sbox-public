using System;

namespace ServicesTests;

[TestClass]
[TestCategory( "LiveBackend" )]
public class StatsTest
{
	/// <summary>
	/// Stats are looked up by the game's Workshop ID, which comes from its fetched package.
	/// </summary>
	[TestInitialize]
	public async Task FetchGame() => await Sandbox.Package.Fetch( "facepunch.ss1", false );

	[TestMethod]
	public async Task GlobalStats()
	{
		var stats = Sandbox.Services.Stats.GetGlobalStats( "facepunch.ss1" );

		await stats.Refresh();

		foreach ( var stat in stats )
		{
			Console.WriteLine( $"{stat.Name} value: {stat.Value} players: {stat.Players}" );
		}

		Assert.IsTrue( stats.Count() > 0 );
	}

	[TestMethod]
	public async Task PlayerStats()
	{
		var stats = Sandbox.Services.Stats.GetPlayerStats( "facepunch.ss1", 76561197960279927 );

		await stats.Refresh();

		foreach ( var stat in stats )
		{
			Console.WriteLine( $"{stat.Name} value: {stat.Value} last: {stat.Last}" );
		}

		Assert.IsTrue( stats.Count() > 0 );
	}

}
