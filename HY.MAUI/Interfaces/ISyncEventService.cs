using System;
using System.Collections.Generic;
using System.Text;

namespace HY.MAUI.Interfaces
{
    public interface ISyncEventService
    {
        Task<bool> InitCursorAsync();
        Task<bool> SyncAsync(CancellationToken cancellationToken = default);
    }
}
