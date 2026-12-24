using Sandbox.Network;
using System;
using System.Collections.Generic;

namespace Sandbox;

internal class ReplicatedConvars
{
	public StringTable StringTable { get; init; }

	public ReplicatedConvars( string name )
	{
		StringTable = new( name, true );
		StringTable.OnChangeOrAdd += OnTableEntryUpdated;
		StringTable.OnRemoved += OnTableEntryRemoved;
		StringTable.OnSnapshot += OnTableSnapshot;

		ConVarSystem.ConVarChanged += OnConVarChanged;
	}

	/// <summary>
	/// Should be called after the assemblies are loaded. We'll update all the replicated convars now.
	/// </summary>
	public void OnAssembliesLoaded()
	{
		if ( !Networking.IsHost )
			return;

		foreach ( var convar in ConVarSystem.Members.Values )
		{
			if ( !convar.IsReplicated ) continue;

			StringTable.SetString( convar.Name, convar.Value );
		}
	}

	/// <summary>
	/// Adopt the table's values so we and every peer keep the previous host's settings.
	/// </summary>
	public void OnBecameHost()
	{
		foreach ( var (name, entry) in StringTable.Entries )
		{
			var value = entry.ReadAsString();
			var convar = ConVarSystem.Find( name );
			if ( convar is null || !convar.IsReplicated ) continue;
			if ( convar.Value == value ) continue;

			ConVarSystem.SetValue( name, value, true );
		}

		_values.Clear();
	}

	public void Reset()
	{
		StringTable.Reset();

		// what OnWrappedGet reads for replicated convars, including sv_cheats
		_values.Clear();
	}

	/// <summary>
	/// Called any time a ConVar changes.
	/// </summary>
	void OnConVarChanged( Command convar, string oldValue )
	{
		if ( !Networking.IsHost ) return;
		if ( !convar.IsReplicated ) return;

		StringTable.SetString( convar.Name, convar.Value );

		if ( Networking.IsActive && convar.Value != oldValue )
			Announce( convar.Name, convar.Value );
	}

	/// <summary>
	/// Tell the player the host changed a setting, in the chat and the console
	/// </summary>
	static void Announce( string name, string value )
	{
		Sandbox.Platform.Chat.AddNotice( "tune", $"Server cvar '{name}' changed to {value}" );
	}

	void OnTableEntryUpdated( StringTable.Entry entry )
	{
		if ( Networking.IsHost ) return; // host table shouldn't update host table!

		var newValue = entry.ReadAsString();

		// no change
		var known = _values.TryGetValue( entry.Name, out var oldValue );
		if ( known && oldValue == newValue )
			return;

		_values[entry.Name] = newValue;

		// The first we hear of one is the host's value as we join, not a change
		if ( known )
			Announce( entry.Name, newValue );

		// we only ever see sv_cheats through this table, so no change notification fires for it
		if ( entry.Name.Equals( ConVarSystem.CheatsVariableName, StringComparison.OrdinalIgnoreCase ) && !newValue.ToBool() )
		{
			ConVarSystem.ResetCheatConVars();
		}

	}

	void OnTableEntryRemoved( StringTable.Entry entry )
	{
		_values.Remove( entry.Name );
	}

	void OnTableSnapshot()
	{
		_values.Clear();

		foreach ( var (_, entry) in StringTable.Entries )
		{
			OnTableEntryUpdated( entry );
		}
	}

	private readonly Dictionary<string, string> _values = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Get the value of a replicated ConVar.
	/// </summary>
	public bool TryGetValue( string name, out string value )
	{
		return _values.TryGetValue( name, out value );
	}
}
