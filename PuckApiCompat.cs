using System;
using System.Reflection;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// The 2026-12 Puck singletons keep their live object in a private static field
/// named instance. There is no public Instance property.
/// </summary>
internal static class PuckSingletons
{
    internal static T Get<T>() where T : UnityEngine.Object
    {
        Type cursor = typeof(T).BaseType;
        while (cursor != null)
        {
            if (cursor.IsGenericType)
            {
                string name = cursor.GetGenericTypeDefinition().Name;
                if (name.StartsWith("MonoBehaviourSingleton", StringComparison.Ordinal)
                    || name.StartsWith("NetworkBehaviourSingleton", StringComparison.Ordinal))
                {
                    FieldInfo field = cursor.GetField("instance", BindingFlags.Static | BindingFlags.NonPublic);
                    return field?.GetValue(null) as T;
                }
            }
            cursor = cursor.BaseType;
        }
        return UnityEngine.Object.FindFirstObjectByType<T>();
    }
}

/// <summary>
/// Calls into the current Puck assemblies. Username, number, stamina, and HasFallen
/// are public getters over private network variables. Spawns and despawns go through events.
/// </summary>
internal static class PuckApiCompat
{
        private static readonly FieldInfo UsernameField =
            typeof(Player).GetField("username", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo NumberField =
            typeof(Player).GetField("number", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo HasFallenField =
            typeof(PlayerBody).GetField("hasFallen", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo StaminaField =
            typeof(PlayerBody).GetField("stamina", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo SlidingField =
            typeof(PlayerBody).GetField("isSliding", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo DashMethod =
            typeof(PlayerBody).GetMethod("Dash", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo ShaftPidField =
            typeof(Stick).GetField("shaftHandlePIDController", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo BladePidField =
            typeof(Stick).GetField("bladeHandlePIDController", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static Puck SpawnPuck(Vector3 position, Quaternion rotation, bool isReplay = false)
        {
            Puck puck = null;
            EventManager.Trigger(new PuckSpawnRequested(position, rotation, isReplay, spawned => puck = spawned));
            return puck;
        }

        internal static void SetUsername(Player player, string username)
        {
            if (player == null || UsernameField == null)
                return;

            NetworkVariable<FixedString32Bytes> variable =
                UsernameField.GetValue(player) as NetworkVariable<FixedString32Bytes>;
            if (variable != null)
                variable.Value = new FixedString32Bytes(username ?? string.Empty);
        }

        internal static void SetHasFallen(PlayerBody body, bool hasFallen)
        {
            if (body == null || HasFallenField == null)
                return;

            NetworkVariable<bool> variable = HasFallenField.GetValue(body) as NetworkVariable<bool>;
            if (variable != null)
                variable.Value = hasFallen;
        }

        internal static void SetNumber(Player player, int number)
        {
            if (player == null || NumberField == null)
                return;
            NetworkVariable<int> variable = NumberField.GetValue(player) as NetworkVariable<int>;
            if (variable != null)
                variable.Value = number;
        }

        internal static void SetStamina(PlayerBody body, float stamina)
        {
            if (body == null || StaminaField == null)
                return;
            try
            {
                object variable = StaminaField.GetValue(body);
                PropertyInfo value = variable?.GetType().GetProperty("Value");
                if (value != null && value.CanWrite)
                    value.SetValue(variable, stamina);
            }
            catch
            {
                // stamina is a CompressedNetworkVariable owned by the bot client.
                // A failed refill must not abort the caller.
            }
        }

        internal static void SetSliding(PlayerBody body, bool sliding)
        {
            if (body == null || SlidingField == null)
                return;
            object variable = SlidingField.GetValue(body);
            PropertyInfo value = variable?.GetType().GetProperty("Value");
            if (value != null && value.CanWrite)
                value.SetValue(variable, sliding);
        }

        internal static void Dash(PlayerBody body, float direction)
        {
            if (body == null || DashMethod == null)
                return;
            // DashRight/DashLeft are gone. Both were Dash(+1) and Dash(-1), and
            // Dash() itself requires the body to already be sliding.
            DashMethod.Invoke(body, new object[] { direction });
        }

        internal static void Teleport(PlayerBody body, Vector3 position, Quaternion rotation)
        {
            if (body == null)
                return;

            // The stick is a sibling of the body, held on by a stiff PID. Moving only
            // the body leaves the stick on the old rink; the next physics step hauls
            // it across the sheet and that sweep launches every puck it touches.
            Stick stick = body.Player != null ? body.Player.Stick : null;
            Vector3 stickLocalPos = Vector3.zero;
            Quaternion stickLocalRot = Quaternion.identity;
            if (stick != null)
            {
                stickLocalPos = body.transform.InverseTransformPoint(stick.transform.position);
                stickLocalRot = Quaternion.Inverse(body.transform.rotation) * stick.transform.rotation;
            }

            SnapRigidbody(body.transform, body.GetComponent<Rigidbody>(), position, rotation);

            if (stick == null)
                return;

            Vector3 stickWorld = body.transform.TransformPoint(stickLocalPos);
            Quaternion stickWorldRot = body.transform.rotation * stickLocalRot;
            Rigidbody stickBody = stick.Rigidbody != null ? stick.Rigidbody : stick.GetComponent<Rigidbody>();
            SnapRigidbody(stick.transform, stickBody, stickWorld, stickWorldRot);
            ResetPid(ShaftPidField, stick);
            ResetPid(BladePidField, stick);
        }

        private static void SnapRigidbody(Transform transform, Rigidbody rigidbody, Vector3 position, Quaternion rotation)
        {
            if (transform != null)
                transform.SetPositionAndRotation(position, rotation);
            if (rigidbody == null)
                return;
            rigidbody.position = position;
            rigidbody.rotation = rotation;
            rigidbody.linearVelocity = Vector3.zero;
            rigidbody.angularVelocity = Vector3.zero;
        }

        private static void ResetPid(FieldInfo field, Stick stick)
        {
            if (field == null || stick == null)
                return;
            (field.GetValue(stick) as Vector3PIDController)?.Reset();
        }

        internal static void DespawnPuck(Puck puck)
        {
            if (puck == null)
                return;
            EventManager.Trigger(new PuckDespawnRequested(puck));
        }

        internal static Player SpawnPlayer(
            ulong clientId,
            PlayerGameState gameState,
            PlayerCustomizationState customization,
            PlayerHandedness handedness,
            string steamId,
            string username,
            int number,
            int patreonLevel,
            int adminLevel,
            bool isMuted,
            bool isReplay)
        {
            Player spawned = null;
            EventManager.Trigger(new PlayerSpawnRequested(
                clientId,
                gameState,
                customization,
                handedness,
                steamId ?? string.Empty,
                username ?? string.Empty,
                number,
                patreonLevel,
                adminLevel,
                0,
                IsMuted: isMuted,
                IsReplay: isReplay,
                IsBot: true,
                Spawned: player => spawned = player));
            return spawned;
        }

        internal static Puck GetPuckByNetworkObjectId(ulong networkObjectId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null
                || !network.SpawnManager.SpawnedObjects.TryGetValue(networkObjectId, out NetworkObject networkObject)
                || networkObject == null)
                return null;
            return networkObject.GetComponent<Puck>();
        }

        internal static Type ResolveType(string typeName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(typeName);
                if (type != null)
                    return type;
            }
            return null;
        }

        internal static Component FindFirst(string typeName)
        {
            Type type = ResolveType(typeName);
            if (type == null)
                return null;
            return UnityEngine.Object.FindFirstObjectByType(type, FindObjectsInactive.Include) as Component;
        }

        internal static UIScoreboard Scoreboard =>
            UnityEngine.Object.FindFirstObjectByType<UIScoreboard>(FindObjectsInactive.Include);

        internal static UIPauseMenu PauseMenu =>
            UnityEngine.Object.FindFirstObjectByType<UIPauseMenu>(FindObjectsInactive.Include);

        internal static UIChat Chat =>
            UnityEngine.Object.FindFirstObjectByType<UIChat>(FindObjectsInactive.Include);

        internal static UIGameState GameStateView =>
            UnityEngine.Object.FindFirstObjectByType<UIGameState>(FindObjectsInactive.Include);

        internal static UIMinimap Minimap =>
            UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);

        internal static void SetViewDisplayed(UIView view, bool visible)
        {
            if (view == null || view.View == null)
                return;
            view.View.style.display = visible ? StyleKeyword.Null : DisplayStyle.None;
        }
    }
