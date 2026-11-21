using System;

namespace Cubuild
{
    /// <summary>Animation/gameplay state for the ground-bound Howler.</summary>
    public enum HowlerState
    {
        Idle,
        Seeking,
        Windup,
        Cooldown,
    }

    /// <summary>
    /// Small deterministic state machine, kept independent of world/navigation code so scream
    /// timing and interruption behavior can be tested without constructing a game world.
    /// </summary>
    public sealed class HowlerStateMachine
    {
        public const float WindupSeconds = 2.25f;
        public const float CooldownSeconds = 75f;
        public const float InterruptRetrySeconds = 4f;
        public const float ScreamRange = 2.6f;

        private float _windupRemaining;
        private float _cooldownRemaining;
        private float _retryRemaining;

        public HowlerState State { get; private set; } = HowlerState.Idle;
        public float WindupProgress => State == HowlerState.Windup
            ? Math.Clamp(1f - _windupRemaining / WindupSeconds, 0f, 1f)
            : 0f;
        public float CooldownRemaining => _cooldownRemaining;

        /// <summary>Advance by one simulation step; true exactly once when a scream completes.</summary>
        public bool Update(float deltaSeconds, bool hasTarget, double targetDistance, bool interrupted)
        {
            float dt = float.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0f, 0.25f) : 0f;
            _retryRemaining = Math.Max(0f, _retryRemaining - dt);
            _cooldownRemaining = Math.Max(0f, _cooldownRemaining - dt);

            if (interrupted && State == HowlerState.Windup)
            {
                State = HowlerState.Seeking;
                _windupRemaining = 0f;
                _retryRemaining = InterruptRetrySeconds;
                return false;
            }

            if (State == HowlerState.Cooldown && _cooldownRemaining <= 0f)
                State = hasTarget ? HowlerState.Seeking : HowlerState.Idle;

            if (!hasTarget)
            {
                if (State is HowlerState.Windup or HowlerState.Seeking)
                {
                    State = HowlerState.Idle;
                    _windupRemaining = 0f;
                }
                return false;
            }

            if (State == HowlerState.Idle) State = HowlerState.Seeking;
            if (State == HowlerState.Cooldown) return false;

            if (State == HowlerState.Seeking)
            {
                if (targetDistance > ScreamRange || _retryRemaining > 0f) return false;
                State = HowlerState.Windup;
                _windupRemaining = WindupSeconds;
            }

            if (State != HowlerState.Windup) return false;
            _windupRemaining = Math.Max(0f, _windupRemaining - dt);
            if (_windupRemaining > 0f) return false;

            State = HowlerState.Cooldown;
            _cooldownRemaining = CooldownSeconds;
            return true;
        }
    }

    /// <summary>Optional animation data carried through the renderer's per-frame mob snapshot.</summary>
    public interface IHowlerRenderable
    {
        HowlerState HowlerState { get; }
        float HowlerWindupProgress { get; }
    }

    /// <summary>
    /// Alarm/support enemy. It follows an activity hotspot supplied by the world, never receives
    /// the ordinary hostile player-chase target, and performs its scream on the ground. Until
    /// Howler assets arrive its MobDefinition deliberately points at the generic zombie model and
    /// texture; the entity ID remains "howler" so assets can replace the placeholder later.
    /// </summary>
    public sealed class HowlerEntity : GenericMobEntity, IHowlerRenderable
    {
        private readonly HowlerStateMachine _stateMachine = new();
        private float _targetRefreshTimer;
        private Point3D? _activityTarget;
        private Point3D _navigationTarget;
        private bool _hasNavigationTarget;
        private bool _interruptPending;
        private bool _hasStopGoal;

        /// <summary>Supplied by GameWorld; returns the best loaded activity hotspot near this mob.</summary>
        public Func<Point3D, Point3D?>? ActivityTargetSource { get; set; }

        /// <summary>Called once when a wind-up completes, before cooldown begins.</summary>
        public Action<Point3D, Point3D>? OnScream { get; set; }

        public HowlerState HowlerState => _stateMachine.State;
        public float HowlerWindupProgress => _stateMachine.WindupProgress;
        public override string MobTypeName => "howler";

        protected override bool UsesExternalPathGoal => true;
        protected override bool PanicsWhenDamaged => false;

        public HowlerEntity(MobDefinition definition, Point3D position, float yaw)
            : base(definition, position, yaw)
        {
            Hostile = false;
            MaxSpeed = Math.Min(MaxSpeed, 1.65f);
        }

        public override bool Damage(int amount, double srcX, double srcZ) => Damage(amount, srcX, srcZ, true);

        public override bool Damage(int amount, double srcX, double srcZ, bool hasSource)
        {
            bool damaged = base.Damage(amount, srcX, srcZ, hasSource);
            if (damaged && HowlerState == HowlerState.Windup) _interruptPending = true;
            return damaged;
        }

        public override void Update(float dt, ChunkManager manager)
        {
            if (IsDead || Removed)
            {
                base.Update(dt, manager);
                return;
            }

            RefreshTarget(dt);
            double distance = _activityTarget.HasValue ? DistanceToTarget(Position, _activityTarget.Value) : double.PositiveInfinity;
            HowlerState previousState = HowlerState;
            bool completed = _stateMachine.Update(dt, _activityTarget.HasValue, distance, _interruptPending);
            _interruptPending = false;

            if (HowlerState == HowlerState.Windup)
            {
                if (previousState != HowlerState.Windup || !_hasStopGoal)
                {
                    SetPathGoal(Position.X, Position.Z, 16.0);
                    _hasStopGoal = true;
                }
            }
            else if (_activityTarget.HasValue)
            {
                if (_hasStopGoal || !HasPathGoalNear(_activityTarget.Value))
                {
                    SetNavigationGoal((int)Math.Floor(_activityTarget.Value.X),
                        (int)Math.Floor(_activityTarget.Value.Y),
                        (int)Math.Floor(_activityTarget.Value.Z), 96.0);
                    _hasStopGoal = false;
                    _navigationTarget = _activityTarget.Value;
                    _hasNavigationTarget = true;
                }
            }
            else if (!_hasStopGoal)
            {
                // No remembered activity: wait in place rather than reverting to the wander brain.
                SetPathGoal(Position.X, Position.Z, 16.0);
                _hasStopGoal = true;
            }

            base.Update(dt, manager);

            if (completed && _activityTarget.HasValue)
                OnScream?.Invoke(Position, _activityTarget.Value);
        }

        private void RefreshTarget(float dt)
        {
            _targetRefreshTimer -= Math.Max(0f, dt);
            if (_targetRefreshTimer > 0f) return;
            _targetRefreshTimer = 3.0f;

            Point3D? next = ActivityTargetSource?.Invoke(Position);
            if (next.HasValue != _activityTarget.HasValue
                || (next.HasValue && _activityTarget.HasValue
                    && HorizontalDistance(next.Value, _activityTarget.Value) > 4.0))
            {
                _activityTarget = next;
                _hasStopGoal = false;
                _hasNavigationTarget = false;
            }
        }

        private bool HasPathGoalNear(Point3D target)
        {
            return _hasNavigationTarget && HorizontalDistance(_navigationTarget, target) <= 0.01;
        }

        private static double HorizontalDistance(Point3D a, Point3D b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static double DistanceToTarget(Point3D a, Point3D b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
