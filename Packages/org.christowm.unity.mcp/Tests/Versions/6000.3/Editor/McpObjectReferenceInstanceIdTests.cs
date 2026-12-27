using System.Globalization;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityMcp.Editor.MCP;
using UnityMcp.Tests.Editor.Shared;

namespace UnityMcp.Tests.Editor.V6000_3
{
    /// <summary>
    /// Instance ID wire-format tests for Unity 6.3.x LTS only.
    /// </summary>
    public class McpObjectReferenceInstanceIdTests : EditorTestBase
    {
        [Test]
        public void InstanceId_RoundTripsThroughWireFormat()
        {
            var go = Track(new GameObject("__mcp_instance_id_6000_3"));
            var token = McpObjectReference.ToJToken(go);
            var resolved = McpObjectReference.ToGameObject(token);

            Assert.AreSame(go, resolved);
            Assert.AreEqual(go.GetInstanceID(), (int)token);
        }

        [Test]
        public void InstanceId_AcceptsStringEncodedWireId()
        {
            var go = Track(new GameObject("__mcp_instance_id_str_6000_3"));
            var stringToken = new JValue(go.GetInstanceID().ToString(CultureInfo.InvariantCulture));
            var resolved = McpObjectReference.ToGameObject(stringToken);

            Assert.AreSame(go, resolved);
        }
    }
}
