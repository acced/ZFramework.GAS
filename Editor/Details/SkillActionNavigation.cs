using UnityEngine;
using UnityEditor;

namespace ZFramework.GAS.Editor
{
    public static class SkillActionNavigation
    {
        public static void Select(SkillDocument document, Issue issue)
        {
            string track = issue.Track ?? (string.IsNullOrEmpty(issue.PropertyPath) ? null : "@field");
            document.Selection.Select(issue.Asset, track, issue.ElementId ?? issue.PropertyPath);
            if (track == "@field" && issue.PropertyPath?.IndexOf("ctions.Array.data[", System.StringComparison.Ordinal) >= 0)
                document.OpenFlow();
        }

        internal static string FindActionPath(SerializedObject so, string actionId)
        {
            if (string.IsNullOrEmpty(actionId)) return null;
            var property = so.GetIterator();
            while (property.Next(true))
                if (property.name == "id" && property.propertyType == SerializedPropertyType.String && property.stringValue == actionId)
                {
                    int dot = property.propertyPath.LastIndexOf('.');
                    return dot > 0 ? property.propertyPath.Substring(0, dot) : "";
                }
            return null;
        }

        public static bool Select(SkillDocument document, string actionId)
        {
            if (string.IsNullOrEmpty(actionId)) return false;
            foreach (var asset in document.Assets)
                if (FindActionPath(document.Serialized(asset), actionId) is { } path)
                {
                    document.Selection.Select(asset, "@field", path);
                    return true;
                }
            return false;
        }
    }
}
