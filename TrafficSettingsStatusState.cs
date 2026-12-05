using System;

namespace TrafficSettings
{
    public enum TrafficSettingsStatusKind
    {
        None = 0,
        Busy = 1,
        Success = 2,
        Warning = 3,
        Error = 4,
    }

    public static class TrafficSettingsStatusState
    {
        private static int s_StateVersion;
        private static TrafficSettingsStatusKind s_Kind;
        private static string s_Message = "Ready";

        public static int StateVersion => s_StateVersion;
        public static TrafficSettingsStatusKind Kind => s_Kind;
        public static string Message => s_Message ?? "Ready";
        public static bool IsBusy => s_Kind == TrafficSettingsStatusKind.Busy;

        public static void ShowBusy(string message)
        {
            SetState(TrafficSettingsStatusKind.Busy, message);
        }

        public static void ShowResult(TrafficSettingsStatusKind kind, string message)
        {
            if (kind == TrafficSettingsStatusKind.None || kind == TrafficSettingsStatusKind.Busy)
            {
                kind = TrafficSettingsStatusKind.Success;
            }

            SetState(kind, message);
        }

        public static void Clear()
        {
            SetState(TrafficSettingsStatusKind.None, "Ready");
        }

        private static void SetState(TrafficSettingsStatusKind kind, string message)
        {
            string normalizedMessage = string.IsNullOrEmpty(message) ? "Ready" : message;
            if (s_Kind == kind && s_Message == normalizedMessage)
            {
                return;
            }

            s_Kind = kind;
            s_Message = normalizedMessage;
            s_StateVersion++;
        }
    }
}
