using System;

namespace Sandbox;

/// <summary>Remember where a game was opened until the player launches it.</summary>
public sealed class DiscoveryContext
{
	public string Surface { get; init; }
	public string Referrer { get; init; }
}

public static class Discovery
{
	static string clickedIdent;
	static DiscoveryContext clickedContext;
	static RealTimeSince clickedAge;

	public static void Clicked( DiscoveryContext context, Package package ) => Clicked( context, package?.FullIdent );

	public static void Clicked( DiscoveryContext context, string ident )
	{
		clickedIdent = ident;
		clickedContext = context;
		clickedAge = 0;
	}

	// Carry the route on game.load instead of emitting a second event for the same action.
	public static void Launching( Package package, string via, string fallback = null )
	{
		if ( package is null ) return;

		var context = ContextFor( package.FullIdent );
		Api.Activity.GameRequested( OriginFor( context, package.FullIdent, "menu", via, fallback ) );
		Shutdown();
	}

	internal static DiscoveryContext ContextFor( string ident )
	{
		return clickedAge < 30 * 60 && clickedIdent is not null && ident is not null &&
			string.Equals( clickedIdent.Split( '#' )[0], ident.Split( '#' )[0], StringComparison.OrdinalIgnoreCase )
			? clickedContext : null;
	}

	internal static Api.Activity.Origin OriginFor( DiscoveryContext context, string ident, string kind, string via, string fallback )
	{
		var web = context?.Surface == "web";
		return new( web ? "web" : kind, ident, context?.Surface ?? fallback, Via: via,
			Referrer: web ? Api.Activity.NormalizeWebReferrer( context.Referrer ) : null );
	}

	internal static void Shutdown()
	{
		clickedIdent = null;
		clickedContext = null;
	}
}
