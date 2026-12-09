using Sandbox;
using System;

public sealed class AnimationIkModulator : Component, Component.ExecuteInEditor
{
    [RequireComponent]
    private Dresser _dresser { get; set; }

    [RequireComponent]
    private SkinnedModelRenderer _body { get; set; }

    [Property]
    public bool Clothing { get; set; } = false;

    private float _phaseOffsetPelvis;
    private float _phaseOffsetLeftFoot;
    private float _phaseOffsetRightFoot;

    protected override void OnStart()
    {
        _phaseOffsetPelvis = Random.Shared.Float( 0f, MathF.PI * 2f );
        _phaseOffsetLeftFoot = Random.Shared.Float( 0f, MathF.PI * 2f );
        _phaseOffsetRightFoot = Random.Shared.Float( 0f, MathF.PI * 2f );

        if ( Clothing )
        {
            _dresser.Randomize();
        }
    }

    protected override void OnUpdate()
    {
        var parameters = _body.Animation.Parameters;
        parameters.Set( "pelvis_offset_height", MathF.Sin( Time.Now * 3.3f + _phaseOffsetPelvis ) * 3.0f );
        parameters.Set( "ik.foot_left.additive_height_offset", MathF.Sin( Time.Now * 5.1f + _phaseOffsetLeftFoot ) * 2.0f );
        parameters.Set( "ik.foot_right.additive_height_offset", MathF.Sin( Time.Now * 5.7f + _phaseOffsetRightFoot ) * 2.0f );
    }
}
