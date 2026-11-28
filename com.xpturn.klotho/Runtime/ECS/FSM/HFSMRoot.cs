using System.Collections.Generic;
using System.Threading;

namespace xpTURN.Klotho.ECS.FSM
{
    public class HFSMRoot
    {
        public int RootId;
        public int DefaultStateId;
        public HFSMStateNode[] States;

        // Copy-on-write: a writer publishes a new dictionary under _registryLock and never changes one already
        // published, so a reader reads the reference once and looks up without a lock. The editor's HFSM window
        // reads this field by name as a Dictionary<int, HFSMRoot>; keep both.
        private static Dictionary<int, HFSMRoot> _registry = new Dictionary<int, HFSMRoot>();
        private static readonly object _registryLock = new object();

        /// <summary>Registers a root. Re-registering the same instance is a no-op; registering a
        /// different instance under an already-used id throws (call <see cref="Clear"/> first).
        /// <para>Safe from any thread, also while other threads read the registry: a reader sees it before
        /// or after the registration, never in between. Each registration allocates the registry anew, so
        /// register when building graphs, not per tick.</para></summary>
        public static void Register(HFSMRoot root)
        {
            lock (_registryLock)
            {
                var current = _registry;
                if (current.TryGetValue(root.RootId, out var existing))
                {
                    if (ReferenceEquals(existing, root)) return; // idempotent re-register
                    throw new System.InvalidOperationException(
                        $"HFSMRoot {root.RootId} already registered with a different instance. Call Clear() first.");
                }
                var next = new Dictionary<int, HFSMRoot>(current) { [root.RootId] = root };
                Volatile.Write(ref _registry, next);
            }
        }

        public static bool Has(int rootId) => Volatile.Read(ref _registry).ContainsKey(rootId);
        public static HFSMRoot Get(int rootId) => Volatile.Read(ref _registry).TryGetValue(rootId, out var root)
            ? root : throw new System.ArgumentException($"Unknown HFSMRoot: {rootId}");

        /// <summary>Empties the registry. For tests / editor domain-reload teardown — not for runtime use.
        /// Thread-safe like <see cref="Register"/>.</summary>
        public static void Clear()
        {
            lock (_registryLock)
                Volatile.Write(ref _registry, new Dictionary<int, HFSMRoot>());
        }
    }

    public class HFSMStateNode
    {
        public int StateId;
        public int ParentId;
        public int DefaultChildId;

        /// <summary>Display name declared with <see cref="HFSMBuilder.StateBuilder.Named"/>; null when none was.
        /// Display only — tools and logs read it, the runtime never does. It is not part of any snapshot or hash,
        /// so logic must not branch on it: renaming a state must never change behaviour.</summary>
        public string Name;

        public AIAction[] OnEnterActions;
        public AIAction[] OnUpdateActions;
        public AIAction[] OnExitActions;

        public HFSMTransitionNode[] Transitions;
    }

    public class HFSMTransitionNode
    {
        public int Priority;
        public int TargetStateId;
        public HFSMDecision Decision;
        public int EventId;
    }
}
