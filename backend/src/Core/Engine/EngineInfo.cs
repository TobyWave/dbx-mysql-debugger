namespace DbxMySqlDebugger.Engine;

/// <summary>Version of the helper objects this sidecar expects on the MySQL server.</summary>
public static class EngineInfo
{
    /// <summary>
    /// 0.2.4: adds single-writer dbg_eval_req/dbg_eval_res tables and dbg_run_target_eval so paused
    /// sessions can evaluate TEMPORARY TABLEs and real @@session.* variables on the target connection;
    /// adds dbg_target_state.target_conn_id and Attach-mode claim/detach cleanup in dbg_leave.
    /// </summary>
    public const string LatestVersion = "0.2.4";
}
