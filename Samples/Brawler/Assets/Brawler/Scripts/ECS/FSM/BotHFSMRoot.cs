using xpTURN.Klotho.ECS.FSM;

namespace Brawler
{
    /// <summary>
    /// Bot AI state-graph definition.
    /// Built as a flat FSM (5 states).
    /// <see cref="Create"/> builds a new isolated root on every call, with its own decision and action
    /// instances, so each simulation runs its bots on a root built from its own data assets. Rooms of a
    /// dedicated server tick in parallel; a root shared between simulations would carry one room's assets
    /// and per-execution state (the skill command <see cref="SkillUpdateAction"/> fills) into another.
    /// </summary>
    public static class BotHFSMRoot
    {
        public const int Id = 1; // RootId stored on each bot's HFSMComponent

        // ── State IDs ─────────────────────────────────────────────────────────
        public const int Idle   = BotStateId.Idle;   // 0
        public const int Chase  = BotStateId.Chase;  // 1
        public const int Attack = BotStateId.Attack; // 2
        public const int Evade  = BotStateId.Evade;  // 3
        public const int Skill  = BotStateId.Skill;  // 4

        // ── Create ────────────────────────────────────────────────────────────
        // Transition priorities live in BotPriority (higher = evaluated first).
        // Evade/Skill are committed states holding only their single exit transition.

        public static HFSMRoot Create(BotBehaviorAsset behavior, BotDifficultyAsset[] diffAssets,
                                      BasicAttackConfigAsset attack, SkillConfigAsset[][] skills)
        {
            var shouldEvade    = new ShouldEvadeDecision(
                                     AIParam.From(new EvadeMarginByDifficulty(diffAssets)),
                                     AIParam.From(new EvadeKnockbackPctByDifficulty(diffAssets)),
                                     AIParam.Const(behavior.StageBoundary));
            var isKnockback    = new IsKnockbackDecision();
            var inAttackRange  = new InAttackRangeDecision(AIParam.Const(attack.MeleeRangeSqr));
            var shouldUseSkill = new ShouldUseSkillDecision(behavior, diffAssets, skills);
            var hasTarget      = new HasTargetDecision();
            var noTarget       = new NoTargetDecision();
            var evadeArrived   = new EvadeArrivedDecision();
            var skillDone      = new SkillActionDoneDecision();

            var clearDest      = new ClearDestinationAction();
            var evadeEnter     = new EvadeEnterAction(behavior);
            var skillUpdate    = new SkillUpdateAction(behavior, diffAssets, skills);

            return new HFSMBuilder(Id)
                .Default(Idle)
                .State(Idle).Named(nameof(Idle))                   // excludes the self transition
                    .OnEnter(clearDest)
                    .To(Evade,  shouldEvade,    priority: BotPriority.Evade)
                    .To(Chase,  isKnockback,    priority: BotPriority.Knockback)
                    .To(Attack, inAttackRange,  priority: BotPriority.Attack)
                    .To(Skill,  shouldUseSkill, priority: BotPriority.Skill)
                    .To(Chase,  hasTarget,      priority: BotPriority.HasTarget)
                .State(Chase).Named(nameof(Chase))                 // excludes the hasTarget transition
                    .To(Evade,  shouldEvade,    priority: BotPriority.Evade)
                    .To(Chase,  isKnockback,    priority: BotPriority.Knockback)
                    .To(Attack, inAttackRange,  priority: BotPriority.Attack)
                    .To(Skill,  shouldUseSkill, priority: BotPriority.Skill)
                    .To(Idle,   noTarget,       priority: BotPriority.NoTarget)
                .State(Attack).Named(nameof(Attack))               // excludes the self transition
                    .OnEnter(clearDest)
                    .To(Evade,  shouldEvade,    priority: BotPriority.Evade)
                    .To(Chase,  isKnockback,    priority: BotPriority.Knockback)
                    .To(Skill,  shouldUseSkill, priority: BotPriority.Skill)
                    .To(Chase,  hasTarget,      priority: BotPriority.HasTarget)
                    .To(Idle,   noTarget,       priority: BotPriority.NoTarget)
                .State(Evade).Named(nameof(Evade))                 // committed: single exit transition
                    .OnEnter(evadeEnter)
                    .To(Idle,   evadeArrived,   priority: BotPriority.EvadeArrived)
                .State(Skill).Named(nameof(Skill))                 // committed: returns to Chase once the action lock clears
                    .OnEnter(clearDest)
                    .OnUpdate(skillUpdate)
                    .To(Chase,  skillDone,      priority: BotPriority.SkillDone)
                .BuildIsolated();
        }
    }

    /// <summary>State ID constants.</summary>
    public static class BotStateId
    {
        public const int Idle   = 0;
        public const int Chase  = 1;
        public const int Attack = 2;
        public const int Evade  = 3;
        public const int Skill  = 4;
    }

    /// <summary>Transition priorities for the bot HFSM. Higher is evaluated first
    /// (Build sorts each state's transitions by descending priority).</summary>
    public static class BotPriority
    {
        public const int SkillDone    = 100; // Skill → Chase (committed exit)
        public const int Evade        = 90;
        public const int Knockback    = 80;  // → Chase
        public const int Attack       = 70;
        public const int Skill        = 60;
        public const int HasTarget    = 50;  // → Chase
        public const int EvadeArrived = 50;  // Evade → Idle (committed exit)
        public const int NoTarget     = 40;  // → Idle
    }
}
