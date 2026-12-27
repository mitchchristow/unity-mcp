#if UNITY_EDITOR
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityMcp.Editor.MCP
{
    /// <summary>
    /// Bridges MCP wire object IDs across Unity versions.
    /// Unity 6.5+ uses 64-bit EntityId serialized as decimal strings so JavaScript/JSON clients
    /// (which only have 53-bit Number precision) never corrupt IDs.
    /// Unity 6.2–6.4 continue emitting 32-bit InstanceID (int).
    /// All versions accept both string and integer IDs on input.
    /// </summary>
    public static class McpObjectReference
    {
        public static JToken ToJToken(Object obj)
        {
            if (obj == null)
                return 0;

#if UNITY_6000_5_OR_NEWER
            return new JValue(EntityId.ToULong(obj.GetEntityId()).ToString(CultureInfo.InvariantCulture));
#else
            return obj.GetInstanceID();
#endif
        }

        /// <summary>Wire value for anonymous/event payloads (int on 6.2–6.4, decimal string on 6.5+).</summary>
        public static object ToWireValue(Object obj)
        {
            if (obj == null)
                return null;

#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(obj.GetEntityId()).ToString(CultureInfo.InvariantCulture);
#else
            return obj.GetInstanceID();
#endif
        }

        public static ulong GetWireKey(Object obj)
        {
            if (obj == null)
                return 0;

#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(obj.GetEntityId());
#else
            return unchecked((ulong)(uint)obj.GetInstanceID());
#endif
        }

        public static Object ToObject(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;

#if UNITY_6000_5_OR_NEWER
            return FromWireKey(ParseWireUlong(token));
#else
            return LegacyInstanceIdToObject(ParseLegacyInstanceId(token));
#endif
        }

        public static Object ToObject(int instanceId)
        {
#if UNITY_6000_5_OR_NEWER
            return FromWireKey(unchecked((ulong)(uint)instanceId));
#else
            return LegacyInstanceIdToObject(instanceId);
#endif
        }

        public static GameObject ToGameObject(JToken token) => ToObject(token) as GameObject;

        public static GameObject RequireGameObject(JToken token, string paramName = "id")
        {
            var go = ToGameObject(token);
            if (go == null)
                throw new System.Exception($"Object not found for '{paramName}'");
            return go;
        }

        public static GameObject ToGameObject(int instanceId) => ToObject(instanceId) as GameObject;

        public static Object ToObject(ulong wireKey) => FromWireKey(wireKey);

        public static object WireKeyToWireValue(ulong wireKey)
        {
#if UNITY_6000_5_OR_NEWER
            return wireKey.ToString(CultureInfo.InvariantCulture);
#else
            return unchecked((int)(uint)wireKey);
#endif
        }

        public static Object FromWireKey(ulong wireKey)
        {
            if (wireKey == 0)
                return null;

#if UNITY_6000_5_OR_NEWER
            return EditorUtility.EntityIdToObject(EntityId.FromULong(wireKey));
#else
            return LegacyInstanceIdToObject(unchecked((int)(uint)wireKey));
#endif
        }

#if !UNITY_6000_5_OR_NEWER
        private static Object LegacyInstanceIdToObject(int instanceId)
        {
#pragma warning disable CS0618
            return EditorUtility.InstanceIDToObject(instanceId);
#pragma warning restore CS0618
        }

        private static int ParseLegacyInstanceId(JToken token)
        {
            if (token.Type == JTokenType.Integer)
                return token.Value<int>();

            if (token.Type == JTokenType.String)
            {
                string raw = token.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(raw) &&
                    int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    return parsed;
                }
            }

            throw new System.Exception("Invalid object id");
        }
#endif

#if UNITY_6000_5_OR_NEWER
        private static ulong ParseWireUlong(JToken token)
        {
            if (token.Type == JTokenType.String)
            {
                string raw = token.Value<string>()?.Trim();
                if (string.IsNullOrEmpty(raw))
                    throw new System.Exception("Invalid object id");

                if (ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out ulong unsignedVal))
                    return unsignedVal;

                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signedVal))
                    return signedVal < 0 ? unchecked((ulong)(uint)(int)signedVal) : (ulong)signedVal;

                throw new System.Exception("Invalid object id");
            }

            if (token.Type == JTokenType.Integer)
            {
                if (token is JValue jv && jv.Value is ulong u)
                    return u;

                long value = token.Value<long>();
                if (value < 0)
                    return unchecked((ulong)(uint)(int)value);

                return (ulong)value;
            }

            throw new System.Exception("Invalid object id");
        }
#endif
    }
}
#endif
