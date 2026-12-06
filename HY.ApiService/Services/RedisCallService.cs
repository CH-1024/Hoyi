using HY.ApiService.Enums;
using HY.ApiService.Models;
using StackExchange.Redis;
using System.Configuration;
using System.Globalization;
using System.Runtime.InteropServices;

namespace HY.ApiService.Services
{
    public interface IRedisCallService
    {
        Task<CallInfo?> GetCallInfo(string callId);
        Task<bool> IsUserCalling(long userId);
        Task<bool> IsUserPlatformCalling(long userId, int platform);

        Task<CallInfo?> CreateCall(CallType callType, long callerId, int callerPlatform, long calleeId);
        Task<CallInfo?> AcceptCall(string callId, long calleeId, int calleePlatform);
        Task<CallInfo?> CancelCall(string callId, long callerId);
        Task<CallInfo?> RejectCall(string callId, long calleeId, int calleePlatform);
        Task<CallInfo?> HangUpCall(string callId, long userId);
        Task<CallInfo?> CallConnected(string callId, long userId);
        Task<CallInfo?> AbnormalCall(long userId);
        Task<CallInfo?> ExpiryCall(string callId);
    }


    public class RedisCallService : IRedisCallService
    {
        private readonly IConfiguration _configuration;
        private readonly IRedisBaseService _redis;


        public RedisCallService(IConfiguration configuration, IRedisBaseService redis)
        {
            _configuration = configuration;
            _redis = redis;
        }


        private static string CallKey(string callId)
        {
            return $"Call:Info:{callId}";
        }

        private static string UserKey(long userId)
        {
            return $"Call:User:{userId}";
        }

        private string ExpireKey(string callId)
        {
            return $"Call:Expire:{callId}";
        }


        public async Task<CallInfo?> GetCallInfo(string callId)
        {
            var callKey = CallKey(callId);

            var redisValues = new RedisValue[]
            {
                "CallType",
                "CallerId",
                "CallerPlatform",
                "CalleeId",
                "CalleePlatform",
                "CallState",
                "CreateAt",
                "ExpiresAt",
                "StartAt"
            };
            var values = await _redis.HashGetAsync(callKey, redisValues);
            if (values.All(v => string.IsNullOrEmpty(v)))
            {
                return null;
            }

            return new CallInfo
            {
                CallId = callId,
                CallType = Enum.Parse<CallType>(values[0]),
                CallerId = long.Parse(values[1]),
                CallerPlatform = int.Parse(values[2]),
                CalleeId = long.Parse(values[3]),
                CalleePlatform = int.Parse(values[4]),
                CallState = Enum.Parse<CallStatus>(values[5]),
                CreateAt = DateTimeOffset.Parse(values[6]).UtcDateTime,
                ExpiryAt = DateTimeOffset.Parse(values[7]).UtcDateTime,
                StartAt = string.IsNullOrEmpty(values[8]) ? null : DateTimeOffset.Parse(values[8]).UtcDateTime
            };
        }

        public async Task<bool> IsUserCalling(long userId)
        {
            var callId = await GetCallId(userId);
            if (string.IsNullOrEmpty(callId))
            {
                return false;
            }

            var call = await GetCallInfo(callId);

            return call!.CallState == CallStatus.Calling &&
                   call!.CallState == CallStatus.Accepted &&
                   call!.CallState == CallStatus.Connected;
        }

        public async Task<bool> IsUserPlatformCalling(long userId, int platform)
        {
            var callId = await GetCallId(userId);
            if (string.IsNullOrEmpty(callId))
            {
                return false;
            }

            var call = await GetCallInfo(callId);
            if ((call!.CallerId == userId && call!.CallerPlatform == platform) || 
                (call!.CalleeId == userId && call!.CalleePlatform == platform))
            {
                return call.CallState == CallStatus.Calling ||
                       call.CallState == CallStatus.Accepted ||
                       call.CallState == CallStatus.Connected;
            }

            return false;
        }




        public async Task<CallInfo?> CreateCall(CallType callType, long callerId, int callerPlatform, long calleeId)
        {
            var sec = _configuration.GetSection("Expire")?.GetValue<double>("Call") ?? 30;

            var call = new CallInfo
            {
                CallId = Guid.NewGuid().ToString("N"),

                CallType = callType,

                CallerId = callerId,
                CallerPlatform = callerPlatform,

                CalleeId = calleeId,
                CalleePlatform = -1,        // -1: 未知

                CallState = CallStatus.Calling,

                CreateAt = DateTime.UtcNow,
                ExpiryAt = DateTime.UtcNow.AddSeconds(sec),
                //StartAt = ,
            };

            var callKey = CallKey(call.CallId);
            var callerKey = UserKey(call.CallerId);
            var calleeKey = UserKey(call.CalleeId);
            var expireKey = ExpireKey(call.CallId);

            var entries = new HashEntry[]
            {
                new("CallType", call.CallType.ToString()),
                new("CallerId", call.CallerId),
                new("CallerPlatform", call.CallerPlatform),
                new("CalleeId", call.CalleeId),
                new("CalleePlatform", call.CalleePlatform),
                new("CallState", call.CallState.ToString()),
                new("CreateAt", call.CreateAt.ToString("O")),
                new("ExpiresAt", call.ExpiryAt.ToString("O")),
                //new("StartAt", ),
            };

            var transaction = _redis.CreateTransaction();

            // 双方都必须没有正在进行的通话
            transaction.AddCondition(Condition.KeyNotExists(callerKey));
            transaction.AddCondition(Condition.KeyNotExists(calleeKey));

            // 创建通话
            transaction.HashSetAsync(callKey, entries);

            // 建立用户 → CallId 索引
            transaction.StringSetAsync(callerKey, call.CallId);
            transaction.StringSetAsync(calleeKey, call.CallId);

            // 建立过期索引
            transaction.StringSetAsync(expireKey, call.CallId);

            // 设置过期时间
            transaction.KeyExpireAsync(callKey,   call.ExpiryAt.AddSeconds(10));  // 在 ExpireKey 过期后10秒自动清理
            transaction.KeyExpireAsync(callerKey, call.ExpiryAt.AddSeconds(10));  // 在 ExpireKey 过期后10秒自动清理
            transaction.KeyExpireAsync(calleeKey, call.ExpiryAt.AddSeconds(10));  // 在 ExpireKey 过期后10秒自动清理
            transaction.KeyExpireAsync(expireKey, call.ExpiryAt);    // ExpireKey 负责触发 expired

            if (!await transaction.ExecuteAsync())
                return null;

            return call;
        }

        public async Task<CallInfo?> AcceptCall(string callId, long calleeId, int calleePlatform)
        {
            // callId 必须匹配
            var _callId = await GetCallId(calleeId);
            if (string.IsNullOrEmpty(_callId) || _callId != callId)
                return null;

            // calleeId 必须匹配
            var call = await GetCallInfo(callId);
            if (call == null || call.CalleeId != calleeId)
                return null;

            if (call.CallState == CallStatus.Accepted)
                return null;

            var callKey = CallKey(callId);
            var utc = DateTime.UtcNow;

            var entries = new HashEntry[]
            {
                new("CalleePlatform", calleePlatform),
                new("CallState", CallStatus.Accepted.ToString()),
                new("StartAt", utc.ToString("O")),
            };

            if (!await _redis.HashSetAsync(callKey, entries))
                return null;

            call.CalleePlatform = calleePlatform;
            call.CallState = CallStatus.Accepted;
            call.StartAt = utc;

            return call;
        }

        public async Task<CallInfo?> CancelCall(string callId, long callerId)
        {
            // callId 必须匹配
            var _callId = await GetCallId(callerId);
            if (string.IsNullOrEmpty(_callId) || _callId != callId)
                return null;

            // callerId 必须匹配
            var call = await GetCallInfo(callId);
            if (call == null || call.CallerId != callerId)
                return null;

            if (call.CallState == CallStatus.Cancelled)
                return null;

            var callKey = CallKey(callId);

            if (!await _redis.HashSetAsync(callKey, new HashEntry("CallState", CallStatus.Cancelled.ToString())))
                return null;

            call.CallState = CallStatus.Cancelled;

            if (!await EndCall(callId))
                return null;

            return call;
        }

        public async Task<CallInfo?> RejectCall(string callId, long calleeId, int calleePlatform)
        {
            // callId 必须匹配
            var _callId = await GetCallId(calleeId);
            if (string.IsNullOrEmpty(_callId) || _callId != callId)
                return null;

            // calleeId 必须匹配
            var call = await GetCallInfo(callId);
            if (call == null || call.CalleeId != calleeId)
                return null;

            if (call.CallState == CallStatus.Rejected)
                return null;

            var callKey = CallKey(callId);

            var entries = new HashEntry[]
            {
                new("CalleePlatform", calleePlatform),
                new("CallState", CallStatus.Rejected.ToString())
            };

            if (!await _redis.HashSetAsync(callKey, entries))
                return null;

            call.CalleePlatform = calleePlatform;
            call.CallState = CallStatus.Rejected;

            if (!await EndCall(callId))
                return null;

            return call;
        }

        public async Task<CallInfo?> HangUpCall(string callId, long userId)
        {
            // callId 必须匹配
            var _callId = await GetCallId(userId);
            if (string.IsNullOrEmpty(_callId) || _callId != callId)
                return null;

            // callerId/calleeId 必须匹配
            var call = await GetCallInfo(callId);
            if (call == null || (call.CallerId != userId && call.CalleeId != userId))
                return null;

            if (call.CallState == CallStatus.Ended)
                return null;

            var callKey = CallKey(callId);

            if(!await _redis.HashSetAsync(callKey, new HashEntry("CallState", CallStatus.Ended.ToString())))
                return null;

            call.CallState = CallStatus.Ended;

            if (!await EndCall(callId))
                return null;

            return call;
        }

        public async Task<CallInfo?> CallConnected(string callId, long userId)
        {
            // callId 必须匹配
            var _callId = await GetCallId(userId);
            if (string.IsNullOrEmpty(_callId) || _callId != callId)
                return null;

            // callerId/calleeId 必须匹配
            var call = await GetCallInfo(callId);
            if (call == null || (call.CallerId != userId && call.CalleeId != userId))
                return null;

            if (call.CallState == CallStatus.Connected)
                return null;

            var transaction = _redis.CreateTransaction();

            // 删除过期索引
            transaction.KeyDeleteAsync(ExpireKey(call.CallId));

            // 取消过期时间
            transaction.KeyPersistAsync(CallKey(call.CallId));
            transaction.KeyPersistAsync(UserKey(call.CallerId));
            transaction.KeyPersistAsync(UserKey(call.CalleeId));

            if (!await transaction.ExecuteAsync())
                return null;

            var callKey = CallKey(callId);

            if (!await _redis.HashSetAsync(callKey, new HashEntry("CallState", CallStatus.Connected.ToString())))
                return null;

            call.CallState = CallStatus.Connected;

            return call;
        }

        // 不对外公开，仅 OnDisconnectedAsync 调用
        public async Task<CallInfo?> AbnormalCall(long userId)
        {
            var callId = await GetCallId(userId);

            var callKey = CallKey(callId!);

            var call = await GetCallInfo(callId!);
            if (call == null)
                return null;

            if (call.CallState == CallStatus.Abnormal)
                return null;

            if (!await _redis.HashSetAsync(callKey, new HashEntry("CallState", CallStatus.Abnormal.ToString())))
                return null;

            if (!await EndCall(callId!))
                return null;

            return call;
        }

        // 不对外公开，仅 RedisTimeoutService 调用
        public async Task<CallInfo?> ExpiryCall(string callId)
        {
            var callKey = CallKey(callId);

            var call = await GetCallInfo(callId);
            if (call == null)
                return null;

            if (call.CallState == CallStatus.Expired)
                return null;

            if (!await _redis.HashSetAsync(callKey, new HashEntry("CallState", CallStatus.Expired.ToString())))
                return null;

            call.CallState = CallStatus.Expired;

            if (!await EndCall(callId))
                return null;

            return call;
        }

        


        private async Task<bool> EndCall(string callId)
        {
            var callKey = CallKey(callId);
            var expireKey = ExpireKey(callId);

            var values = await _redis.HashGetAsync(callKey, new RedisValue[] { "CallerId", "CalleeId" });
            if (values.All(v => string.IsNullOrEmpty(v)))
            {
                return false;
            }

            var callerKey = UserKey(long.Parse(values[0]));
            var calleeKey = UserKey(long.Parse(values[1]));

            var transaction = _redis.CreateTransaction();

            // 删除通话记录和索引
            transaction.KeyDeleteAsync(callKey);
            transaction.KeyDeleteAsync(callerKey);
            transaction.KeyDeleteAsync(calleeKey);
            transaction.KeyDeleteAsync(expireKey);

            return await transaction.ExecuteAsync();
        }

        private async Task<string?> GetCallId(long userId)
        {
            var userKey = UserKey(userId);

            return await _redis.StringGetAsync(userKey);
        }

    }
}
