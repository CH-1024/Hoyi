using HY.MAUI.Communication.RTC;
using HY.MAUI.Enums;
using SIPSorcery.Net;
using System;
using System.Collections.Generic;
using System.Text;

namespace HY.MAUI.Interfaces
{
    public interface ICallService
    {
        event EventHandler? StateChanged;

        bool IsActive { get; }
        bool IsMinimized { get; }
        string? CallId { get; }
        string? TargetName { get; }
        string? TargetAvatar { get; }
        CallType? CurrentCallType { get; }
        DateTime StartAt { get; }
        TimeSpan Elapsed { get; }
        RTCPeerConnectionState ConnectionState { get; }

        void StartOrAttach(WebRTCService webRTC, string callId, string targetName, string targetAvatar, CallType callType, DateTime startAt, bool isCaller);
        Task EnsureOfferSentAsync();
        Task HangUpAsync();
        void Minimize();
        Task RestoreAsync();
    }
}
