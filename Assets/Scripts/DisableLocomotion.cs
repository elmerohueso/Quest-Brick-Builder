using UnityEngine;

/// <summary>
/// The Meta interaction rig ships with synthetic thumbstick locomotion. Ours must not move the player:
/// the thumbsticks turn whatever each hand is holding (BrickGrabInput / Sandbox.TurnHeldWithThumbsticks).
/// </summary>
/// <remarks>
/// Unchecking FirstPersonLocomotor is not enough: LocomotionEventsConnection calls its handlers directly
/// even when the handler component is disabled, so slide/turn events still move the player (and MRUK's
/// world lock then fights the moved rig). Disable every locomotion component once the scene has loaded.
/// </remarks>
public static class DisableLocomotion
{
    const string LocomotionNamespace = "Oculus.Interaction.Locomotion";

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Disable()
    {
        int disabled = 0;
        foreach (MonoBehaviour behaviour in Object.FindObjectsByType<MonoBehaviour>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (behaviour == null || behaviour.GetType().Namespace != LocomotionNamespace || !behaviour.enabled)
                continue;

            behaviour.enabled = false;
            disabled++;
        }

        Debug.Log($"[Locomotion] Turned off {disabled} locomotion components");
    }
}
