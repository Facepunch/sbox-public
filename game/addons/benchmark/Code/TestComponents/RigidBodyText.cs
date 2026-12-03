public sealed class RigidBodyText : Component
{
	[RequireComponent]
	TextRenderer TextRenderer { get; set; }

	protected override void OnFixedUpdate()
	{
		TextRenderer.Text = $"{Scene.GetAllComponents<Rigidbody>().Count()} RigidBodies";
	}
}
