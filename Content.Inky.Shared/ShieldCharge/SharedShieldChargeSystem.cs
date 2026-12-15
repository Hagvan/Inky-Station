using System.Numerics;
using Content.Inky.Common.ShieldCharge;
using Content.Shared.Actions;
using Content.Shared.CombatMode;
using Content.Shared.Damage.Systems;
using Content.Shared.Hands;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory.Events;
using Content.Shared.Movement.Components;
using Content.Shared.Power.Components;
using Content.Shared.Speech.Components;
using Content.Shared.Stunnable;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Content.Inky.Shared.ShieldCharge;

public sealed partial class SharedShieldChargeSystem : EntitySystem
{
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedStaminaSystem _stamina = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private SharedTransformSystem _transform = default!;


    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SharedShieldChargeComponent, GetItemActionsEvent>(OnGetActions);
        SubscribeLocalEvent<SharedShieldChargeComponent, ShieldChargeEvent>(OnAction);

        SubscribeLocalEvent<SharedShieldChargeComponent, DroppedEvent>(OnDrop);
        SubscribeLocalEvent<SharedShieldChargeComponent, UseInHandEvent>(OnUseInHand);
        SubscribeLocalEvent<SharedShieldChargeComponent, GotEquippedEvent>(OnEquip);
        SubscribeLocalEvent<SharedShieldChargeComponent, GotUnequippedEvent>(OnUnequip);

        SubscribeAllEvent<ShieldBashRequestEvent>(OnShieldBashRequest);

        if (_net.IsServer) // was isclient for clientside hitreg
        {
            SubscribeLocalEvent<ShieldChargingComponent, StartCollideEvent>(OnStartCollide);
            SubscribeLocalEvent<ShieldChargingComponent, EndCollideEvent>(OnEndCollide);
        }

    }

    private void OnStartCollide(Entity<ShieldChargingComponent> ent, ref StartCollideEvent args)
    {
        OnCollide(ent, args.OtherEntity);
    }

    private void OnEndCollide(Entity<ShieldChargingComponent> ent, ref EndCollideEvent args)
    {
        OnCollide(ent, args.OtherEntity);
    }

    private void OnCollide(Entity<ShieldChargingComponent> ent, EntityUid uid)
    {
        if (!_timing.IsFirstTimePredicted)
            return;

        if (HasComp<InputMoverComponent>(uid))
        {
            RaiseLocalEvent(new ShieldBashRequestEvent(GetNetEntity(uid), GetNetEntity(ent.Comp.ChargeProvider))); // was predictiveevent for client side hitreg
        }
    }

    private void OnUseInHand(Entity<SharedShieldChargeComponent> ent, ref UseInHandEvent args)
    {
        StartCharge(ent.Owner, ent.Comp);
    }

    private void OnShieldBashRequest(ShieldBashRequestEvent ev)
    {
        var target = GetEntity(ev.Target);
        var chargeProvider = GetEntity(ev.ChargeProvider);
        if (TryComp<SharedShieldChargeComponent>(chargeProvider, out var chargeComp) &&
            chargeComp.User.HasValue &&
            TryComp<InputMoverComponent>(chargeComp.User.Value, out var inputMoverComponent))
        {
            StartDraggingEntity(chargeProvider, chargeComp, target);
        }
    }

    private void StartDraggingEntity(EntityUid charge, SharedShieldChargeComponent chargeComponent, EntityUid target)
    {
        if (chargeComponent.DraggedEntities.Contains(target))
            return;
        if (TryComp<InputMoverComponent>(target, out var inputMoverComponent) &&
            chargeComponent.User.HasValue)
        {
            inputMoverComponent.CanMove = false;
            Dirty(target, inputMoverComponent);
            chargeComponent.DraggedEntities.Add(target);
            Dirty(charge, chargeComponent);
            _transform.SetParent(target, chargeComponent.User.Value);
            _transform.SetLocalPosition(target, Vector2.Zero);
        }
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var query = EntityQueryEnumerator<SharedActiveShieldChargeComponent, SharedShieldChargeComponent>();
        while (query.MoveNext(out var uid, out var _, out var chargerComp))
        {
            if (chargerComp.IsCharging)
            {
                if (TryComp<TransformComponent>(chargerComp.User, out var transformComponent)
                    && TryComp<PhysicsComponent>(chargerComp.User, out var physicsComponent))
                {
                    var desiredAngle = transformComponent.LocalRotation;
                    if (!desiredAngle.EqualsApprox(chargerComp.ChargeDirection))
                    {
                        var delta = Angle.ShortestDistance(chargerComp.ChargeDirection, desiredAngle);
                        var maxTurn = Angle.FromDegrees(chargerComp.TurnRate * (_timing.CurTime - chargerComp.PrevTime).TotalSeconds);

                        if (delta > maxTurn)
                        {
                            delta = maxTurn;
                        }
                        else if (delta <= -maxTurn)
                        {
                            delta = -maxTurn;
                        }

                        chargerComp.ChargeDirection += delta;
                    }

                    if (_timing.CurTime > chargerComp.ChargeStartTime + chargerComp.Duration)
                    {
                        EndCharge(uid, chargerComp);
                        continue;
                    }

                    if (_timing.CurTime > chargerComp.ChargeStartTime + chargerComp.GracePeriod
                        && physicsComponent.LinearVelocity.Length() < 1f
                        || _timing.CurTime > chargerComp.ChargeStartTime + chargerComp.Duration)
                    {
                        EndCharge(uid, chargerComp, collided: true);
                        continue;
                    }

                    chargerComp.PrevTime = _timing.CurTime;

                    Dirty(uid, chargerComp);
                    _physics.SetLinearVelocity(chargerComp.User.Value, chargerComp.ChargeDirection.ToWorldVec() * chargerComp.ChargeVelocity);
                }
            }
        }
    }

    private void OnDrop(Entity<SharedShieldChargeComponent> ent, ref DroppedEvent args)
    {
        EndCharge(ent.Owner, ent.Comp);
        ent.Comp.User = null;
    }

    private void OnUnequip(Entity<SharedShieldChargeComponent> ent, ref GotUnequippedEvent args)
    {
        EndCharge(ent.Owner, ent.Comp);
        ent.Comp.User = null;
    }

    private void OnEquip(Entity<SharedShieldChargeComponent> ent, ref GotEquippedEvent args)
    {
        ent.Comp.User = args.EquipTarget;
    }

    private void OnAction(Entity<SharedShieldChargeComponent> ent, ref ShieldChargeEvent args)
    {
        StartCharge(ent.Owner, ent.Comp);
    }

    private void OnGetActions(EntityUid uid, SharedShieldChargeComponent component, GetItemActionsEvent args)
    {
        args.AddAction(ref component.ShieldChargeActionEntity, component.ShieldChargeAction);
    }


    private void StartCharge(EntityUid uid, SharedShieldChargeComponent component)
    {
        if (TryComp<CombatModeComponent>(component.User, out var comp) && comp.IsInCombatMode)
        {
            if (TryComp<InputMoverComponent>(component.User, out var inputMoverComponent))
            {
                inputMoverComponent.CanMove = false;
                Dirty(component.User.Value, inputMoverComponent);
                component.IsCharging = true;
                component.ChargeStartTime = _timing.CurTime;
                component.PrevTime = _timing.CurTime;
                if (TryComp<TransformComponent>(component.User, out var transformComponent))
                    component.ChargeDirection = transformComponent.LocalRotation;
                var chargingComp = EnsureComp<ShieldChargingComponent>(component.User.Value);
                chargingComp.ChargeProvider = uid;
                EnsureComp<SharedActiveShieldChargeComponent>(uid);
                Dirty(uid, component);
                if (TryComp<VocalComponent>(component.User, out var vocalComponent) && vocalComponent.EmoteSounds is { } sounds)
                {
                    var proto = _proto.Index(sounds);
                    if (proto == null)
                        return;

                    // try to get specific sound for this emote
                    if (!proto.Sounds.TryGetValue(vocalComponent.ScreamId, out var sound))
                    {
                        // no specific sound - check fallback
                        sound = proto.FallbackSound;
                        if (sound == null)
                            return;
                    }

                    // optional override params > general params for all sounds in set > individual sound params
                    var param = sound.Params;
                    param.Pitch *= 0.82f;

                    _audio.PlayPredicted(sound, uid, component.User.Value, param);
                }
            }
        }
    }

    private void EndCharge(EntityUid uid, SharedShieldChargeComponent component, bool collided = false, bool hitEntity = false)
    {
        if (TryComp<InputMoverComponent>(component.User, out var inputMoverComponent))
        {
            inputMoverComponent.CanMove = true;
            Dirty(component.User.Value, inputMoverComponent);
        }
        component.IsCharging = false;
        RemComp<SharedActiveShieldChargeComponent>(uid);
        if (component.User.HasValue)
        {
            RemComp<ShieldChargingComponent>(component.User.Value);
        }

        if (collided)
        {
            if (component.DraggedEntities.Count > 0)
            {
                _audio.PlayPredicted(component.StrongEntityCollisionSound, uid, component.User);
                /*if ((_timing.CurTime - component.ChargeStartTime).TotalSeconds >= 1.125)
                {
                    _audio.PlayPredicted(component.StrongEntityCollisionSound, uid, component.User);
                    foreach (var ent in component.DraggedEntities)
                    {
                        _stun.AddKnockdownTime(ent, TimeSpan.FromSeconds(5));
                    }
                }
                else
                {
                    _audio.PlayPredicted(component.EntityCollisionSound, uid, component.User);
                    foreach (var ent in component.DraggedEntities)
                    {
                        _stun.AddKnockdownTime(ent, TimeSpan.FromSeconds(2));
                    }
                }*/
                if (_net.IsServer)
                {
                    foreach (var ent in component.DraggedEntities)
                    {
                        _stamina.TakeStaminaDamage(ent, component.ChargeVelocity * 8f * (float) (_timing.CurTime - component.ChargeStartTime).TotalSeconds);
                    }
                }
            }
            else
                _audio.PlayPredicted(component.WallCollisionSound, uid, component.User);
        }

        foreach (var ent in component.DraggedEntities)
        {
            if (TryComp<InputMoverComponent>(ent, out var inputMover))
            {
                inputMover.CanMove = true;
                Dirty(ent, inputMover);
            }
            _transform.AttachToGridOrMap(ent);
        }
        component.DraggedEntities.Clear();

        Dirty(uid, component);
    }
}

[Serializable, NetSerializable]
public sealed class ShieldBashRequestEvent : EntityEventArgs
{
    public NetEntity Target;
    public NetEntity ChargeProvider;

    public ShieldBashRequestEvent(NetEntity target, NetEntity chargeProvider)
    {
        Target = target;
        ChargeProvider = chargeProvider;
    }
}
