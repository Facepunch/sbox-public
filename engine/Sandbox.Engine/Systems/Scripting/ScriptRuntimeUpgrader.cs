using Sandbox.Upgraders;

namespace Sandbox;

/// <summary>
/// Breen owns its executable state. Only persistent values enter the same identity map as game objects.
/// </summary>
[UpgraderGroup( typeof( ReferenceTypeUpgraderGroup ) )]
internal sealed class ScriptRuntimeUpgrader : Hotload.InstanceUpgrader
{
	private Breen.ScriptMigration migration;
	private Breen.ScriptModule module;

	internal void Prepare( Breen.ScriptModule owner )
	{
		module = owner;
		migration = new( GetNewInstance );
		migration.BeginRebind( owner );
	}

	internal void Reset()
	{
		module = null;
		migration = null;
	}

	protected override void OnHotloadStart()
	{
		migration ??= new( GetNewInstance );
		if ( module is not null )
		{
			GetUpgrader<DelegateUpgrader>().RebindCallback = migration.RebindCallback;
			CurrentPath = Hotload.ReferencePath.GetRoot( typeof( Breen.ScriptModule ) );
			ScheduleProcessInstance( module, module );
			CurrentPath = null;
		}
	}

	protected override void OnClearCache()
	{
		GetUpgrader<DelegateUpgrader>().RebindCallback = null;
		Reset();
	}

	/// <inheritdoc />
	public override bool ShouldProcessType( Type type ) => type.Assembly == typeof( Breen.Script ).Assembly;

	protected override bool OnTryCreateNewInstance( object oldInstance, out object newInstance )
	{
		newInstance = oldInstance;
		return true;
	}

	protected override bool OnTryUpgradeInstance( object oldInstance, object newInstance, bool createdElsewhere )
	{
		if ( !ReferenceEquals( oldInstance, newInstance ) ) return false;

		AddCachedInstance( oldInstance, newInstance );
		ScheduleProcessInstance( oldInstance, newInstance );
		return true;
	}

	protected override int OnProcessInstance( object oldInstance, object newInstance )
	{
		migration.Visit( oldInstance );
		return 1;
	}
}
