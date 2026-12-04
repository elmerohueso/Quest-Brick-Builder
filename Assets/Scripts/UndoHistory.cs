using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Undo for building: each grab records where the moved bricks were (and which model they were bonded
/// into). Undo puts them back. Bricks taken out of a menu are removed again, and trashed bricks come
/// back (they're hidden, not deleted, until they fall out of the history). Each step carries a short
/// description of what it changed, for the "Undone: ..." message.
/// </summary>
public static class UndoHistory
{
    const int MaxSteps = 30;

    public class Step
    {
        internal readonly List<(Brick brick, Transform parent, Vector3 position, Quaternion rotation, Brick.Bond bond)> poses =
            new List<(Brick, Transform, Vector3, Quaternion, Brick.Bond)>();
        internal readonly List<Brick> spawned = new List<Brick>();
        internal Brick trashedRoot;
        internal readonly List<Brick> trashed = new List<Brick>();
        internal string label;
        internal bool unbondOnUndo; // Finish Model: undo leaves every part on its own again
    }

    static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    static readonly List<Step> Steps = new List<Step>();

    /// <summary>Raised for each trashed brick brought back by Undo.</summary>
    public static event Action<Brick> Restored;

    public static bool CanUndo => Steps.Count > 0;

    /// <summary>Forgets everything (e.g. when starting over).</summary>
    public static void Clear() => Steps.Clear();

    /// <summary>Starts a step remembering where these bricks are now.</summary>
    public static Step RecordMove(IEnumerable<Brick> bricks, string label = null)
    {
        var step = new Step { label = label };
        foreach (Brick brick in bricks)
            AddPose(step, brick, brick.transform.parent);
        step.label ??= $"moving {Counted(step.poses.Count, "brick")}";
        Push(step);
        return step;
    }

    /// <summary>Like <see cref="RecordMove"/>, but Undo unbonds these bricks instead of rejoining their bonds.</summary>
    public static Step RecordUnbond(IEnumerable<Brick> bricks, string label)
    {
        var step = new Step { label = label, unbondOnUndo = true };
        foreach (Brick brick in bricks)
            AddPose(step, brick, brick.transform.parent);
        Push(step);
        return step;
    }

    /// <summary>Remembers a brick's pose relative to the parent it should go back under.</summary>
    public static void AddPose(Step step, Brick brick, Transform parent)
    {
        Transform t = brick.transform;
        Vector3 position = parent != null ? parent.InverseTransformPoint(t.position) : t.position;
        Quaternion rotation = parent != null ? Quaternion.Inverse(parent.rotation) * t.rotation : t.rotation;
        step.poses.Add((brick, parent, position, rotation, brick.CurrentBond));
    }

    /// <summary>A step whose undo removes these newly created bricks.</summary>
    public static Step RecordSpawn(IEnumerable<Brick> bricks, string label = null)
    {
        var step = new Step { label = label };
        step.spawned.AddRange(bricks);
        step.label ??= $"adding {Counted(step.spawned.Count, "brick")}";
        Push(step);
        return step;
    }

    /// <summary>The step's bricks went in the trash: undo brings them back (hidden until then).</summary>
    public static void MarkTrashed(Step step, Brick root, IEnumerable<Brick> all, string label = null)
    {
        if (step == null)
        {
            step = new Step();
            Push(step);
        }
        step.trashedRoot = root;
        step.trashed.AddRange(all);
        step.label = label ?? $"trashing {Counted(step.trashed.Count, "part")}";
    }

    /// <summary>Whether the step is "this brick was just taken out of a menu".</summary>
    public static bool IsSpawnOf(Step step, Brick brick) => step != null && step.spawned.Contains(brick);

    /// <summary>Drops a step that can't sensibly be undone (e.g. the brick went onto a wrist).</summary>
    public static void Discard(Step step)
    {
        if (step != null)
            Steps.Remove(step);
    }

    /// <summary>
    /// Drops the steps a lock or unlock invalidated by replacing these bricks (see Sandbox.Remove).
    /// A step that still has a hidden trashed model is kept, minus any stale entries.
    /// </summary>
    public static void ForgetBricks(IEnumerable<Brick> bricks)
    {
        if (bricks == null)
            return;

        var removed = new HashSet<Brick>();
        foreach (Brick brick in bricks)
        {
            if (brick != null)
                removed.Add(brick);
        }
        if (removed.Count == 0)
            return;

        for (int i = Steps.Count - 1; i >= 0; i--)
        {
            Step step = Steps[i];

            // A trashed model is hidden, not destroyed: its step must survive so Undo can bring it back.
            if (step.trashedRoot != null && !removed.Contains(step.trashedRoot))
            {
                step.poses.RemoveAll(pose => pose.brick == null || removed.Contains(pose.brick));
                step.spawned.RemoveAll(brick => brick == null || removed.Contains(brick));
                step.trashed.RemoveAll(brick => brick == null || removed.Contains(brick));
                continue;
            }

            // A normal step that references a replaced brick is dropped whole: a partial move could leave
            // the rest of the group behind.
            bool stale = false;
            foreach (var pose in step.poses)
            {
                if (pose.brick == null || removed.Contains(pose.brick))
                {
                    stale = true;
                    break;
                }
            }
            if (!stale)
            {
                foreach (Brick brick in step.spawned)
                {
                    if (brick == null || removed.Contains(brick))
                    {
                        stale = true;
                        break;
                    }
                }
            }

            if (stale || step.poses.Count == 0 && step.spawned.Count == 0)
            {
                Forget(step); // a hidden trashed root that is no longer valid must not be left behind
                Steps.RemoveAt(i);
            }
        }
    }

    static void Push(Step step)
    {
        Steps.Add(step);
        while (Steps.Count > MaxSteps)
        {
            Forget(Steps[0]);
            Steps.RemoveAt(0);
        }
    }

    // A step leaving the history: trashed bricks it was keeping are deleted for real.
    static void Forget(Step step)
    {
        if (step.trashedRoot == null || step.trashedRoot.gameObject.activeSelf)
            return;
        if (Application.isPlaying)
            Object.Destroy(step.trashedRoot.gameObject);
        else
            Object.DestroyImmediate(step.trashedRoot.gameObject);
    }

    /// <summary>Undoes the latest step that still applies. Returns its description, or null if none did.</summary>
    public static string Undo()
    {
        while (Steps.Count > 0)
        {
            Step step = Steps[Steps.Count - 1];
            Steps.RemoveAt(Steps.Count - 1);
            if (Apply(step))
                return step.label;
        }
        return null;
    }

    static bool Apply(Step step)
    {
        bool changed = false;

        foreach (Brick brick in step.spawned)
        {
            if (brick == null || brick.IsStored || brick.IsLocked)
                continue;
            brick.NotifyTrashed(); // e.g. the Parts Bin takes it back
            Object.Destroy(brick.gameObject);
            changed = true;
        }

        if (step.trashedRoot != null && !step.trashedRoot.gameObject.activeSelf)
        {
            ActionLog.Start("undo restore");
            string info = ActionLog.Enabled ? $"{ActionLog.Describe(step.trashedRoot)}; trashed={step.trashed.Count}" : null;
            step.trashedRoot.gameObject.SetActive(true);
            ActionLog.Lap("enable");
            foreach (Brick brick in step.trashed)
                Restored?.Invoke(brick);
            ActionLog.Lap("restored event");
            ActionLog.End(info);
            changed = true;
        }

        foreach ((Brick brick, Transform parent, Vector3 position, Quaternion rotation, Brick.Bond bond) in step.poses)
        {
            if (brick == null || brick.IsStored || brick.IsLocked || brick.IsPreview)
                continue;
            Transform t = brick.transform;
            t.SetParent(parent, worldPositionStays: true);
            if (parent != null)
                t.SetPositionAndRotation(parent.TransformPoint(position), parent.rotation * rotation);
            else
                t.SetPositionAndRotation(position, rotation);
            brick.RejoinBond(step.unbondOnUndo ? null : bond);
            changed = true;
        }
        return changed;
    }
}
