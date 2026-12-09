-- dbx-mysql-debugger engine 0.2.4
--
-- Installed by the sidecar into the helper schema. The sidecar makes that schema the
-- current database, sets sql_mode to '' and runs one statement per "--;;" line.
-- Unqualified table names therefore bind to the helper schema when the routines are
-- created.
--
-- No routine here may return a result set: hooks run inside the debugged routine and a
-- result set would reach whoever called it. Lock functions are used through DO or INTO.
--
-- The debugged connection carries the session id in the user variable @__dbx_dbg_sid.
-- Every routine copies it into a local variable first and compares only that with table
-- columns: a user variable has the session's collation, which need not be the columns'.

-- ============================================================
--  Bookkeeping, used by the debugger's own connection only.
-- ============================================================

--;;
CREATE TABLE IF NOT EXISTS dbg_version (
  version      VARCHAR(32) NOT NULL,
  installed_at TIMESTAMP   NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (version)
) ENGINE = InnoDB

--;; The original definition of every routine that was replaced, until it is restored.
CREATE TABLE IF NOT EXISTS dbg_journal (
  seq                   BIGINT       NOT NULL AUTO_INCREMENT,
  sid                   CHAR(16)     CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  unit                  INT          NOT NULL,
  object_type           VARCHAR(16)  NOT NULL,
  object_schema         VARCHAR(64)  NOT NULL,
  object_name           VARCHAR(64)  NOT NULL,
  create_statement      MEDIUMTEXT   NOT NULL,
  sql_mode              VARCHAR(600) NOT NULL,
  character_set_client  VARCHAR(64)  NOT NULL,
  collation_connection VARCHAR(64)  NOT NULL,
  created_at            TIMESTAMP    NOT NULL DEFAULT CURRENT_TIMESTAMP,
  restored_at           TIMESTAMP    NULL DEFAULT NULL,
  PRIMARY KEY (seq),
  KEY dbg_journal_pending (restored_at, sid)
) ENGINE = InnoDB

-- ============================================================
--  Tables the debugged connection reads or writes.
--
--  MyISAM on purpose: writes survive the routine's own ROLLBACK, and a
--  read never comes from a stale snapshot of a transaction the routine
--  started before the debugger wrote its commands. None of them has an
--  AUTO_INCREMENT column, so LAST_INSERT_ID() is never disturbed.
-- ============================================================

--;;
CREATE TABLE IF NOT EXISTS dbg_session (
  sid         CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  state       TINYINT  NOT NULL,  -- 1 running, 2 paused, 3 finished
  mode        TINYINT  NOT NULL,  -- 0 continue, 1 step into, 2 step over, 3 step out, 4 run to cursor
  anchor      INT      NOT NULL,  -- frame depth that the step mode refers to
  unit        INT      NOT NULL,  -- target of run to cursor
  stmt        INT      NOT NULL,
  pause_error TINYINT  NOT NULL,  -- 1 stop at every error, 0 only where no handler catches it
  park_secs   INT      NOT NULL,
  PRIMARY KEY (sid)
) ENGINE = MyISAM

--;;
CREATE TABLE IF NOT EXISTS dbg_unit (
  sid           CHAR(16)    CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  unit          INT         NOT NULL,
  object_type   VARCHAR(16) NOT NULL,
  object_schema VARCHAR(64) NOT NULL,
  object_name   VARCHAR(64) NOT NULL,
  PRIMARY KEY (sid, unit)
) ENGINE = MyISAM

--;;
CREATE TABLE IF NOT EXISTS dbg_breakpoint (
  sid     CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  unit    INT     NOT NULL,
  stmt    INT     NOT NULL,
  enabled TINYINT NOT NULL DEFAULT 1,
  PRIMARY KEY (sid, unit, stmt)
) ENGINE = MyISAM

--;;
CREATE TABLE IF NOT EXISTS dbg_frame (
  sid      CHAR(16)     CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  depth    INT          NOT NULL,
  unit     INT          NOT NULL,
  stmt     INT          NOT NULL,
  is_error TINYINT      NOT NULL DEFAULT 0,
  error_code INT         NULL,
  sql_state VARCHAR(5)  NULL,
  message  VARCHAR(128) NULL,
  PRIMARY KEY (sid, depth)
) ENGINE = MyISAM

--;;
CREATE TABLE IF NOT EXISTS dbg_variable (
  sid   CHAR(16)    CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  depth INT         NOT NULL,
  seq   INT         NOT NULL,
  name  VARCHAR(64) NOT NULL,
  value LONGBLOB    NULL,
  PRIMARY KEY (sid, depth, name),
  KEY dbg_variable_frame (sid, depth, seq)
) ENGINE = MyISAM

--;; Target connection's live state (written ONLY by the target connection so InnoDB/GTID mode never deadlocks with dbg_session).
CREATE TABLE IF NOT EXISTS dbg_target_state (
  sid            CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  state          TINYINT  NOT NULL,  -- 1 running, 2 paused, 3 detached/timeout
  target_conn_id BIGINT   NULL DEFAULT NULL,
  PRIMARY KEY (sid)
) ENGINE = MyISAM

--;; Target-side read-only eval request (written ONLY by debugger control connection, read by target).
CREATE TABLE IF NOT EXISTS dbg_eval_req (
  sid      CHAR(16)   CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  seq      INT        NOT NULL,
  sql_text MEDIUMTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NOT NULL,
  PRIMARY KEY (sid, seq)
) ENGINE = MyISAM

--;; Target-side read-only eval result (written ONLY by target connection, read by debugger control).
CREATE TABLE IF NOT EXISTS dbg_eval_res (
  sid         CHAR(16)     CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  seq         INT          NOT NULL,
  status      TINYINT      NOT NULL DEFAULT 1, -- 1 ok, 2 error
  is_null     TINYINT      NOT NULL DEFAULT 0,
  result_text LONGTEXT     CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NULL,
  error_msg   VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NULL,
  PRIMARY KEY (sid, seq)
) ENGINE = MyISAM

--;; Variable values edited while paused, applied back to the routine when it resumes.
--;; Append-only per session (keyed by monotonic seq from debugger) so target only reads it.
DROP TABLE IF EXISTS dbg_override

--;;
CREATE TABLE dbg_override (
  sid     CHAR(16)    CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  seq     INT         NOT NULL,
  depth   INT         NOT NULL,
  name    VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NOT NULL,
  is_null TINYINT     NOT NULL DEFAULT 0,
  value   LONGTEXT    CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NULL,
  PRIMARY KEY (sid, seq),
  KEY dbg_override_frame (sid, depth, seq)
) ENGINE = MyISAM

--;; Always-InnoDB append-only override table for lockless Stored Functions & Triggers.
--;; InnoDB allows concurrent INSERT by _admin while _target holds MDL_SHARED_READ (prelocking).
CREATE TABLE IF NOT EXISTS dbg_lockless_override (
  sid     CHAR(16)    CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  seq     INT         NOT NULL,
  depth   INT         NOT NULL,
  name    VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NOT NULL,
  is_null TINYINT     NOT NULL DEFAULT 0,
  value   LONGTEXT    CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NULL,
  PRIMARY KEY (sid, seq),
  KEY dbg_lockless_override_frame (sid, depth, seq)
) ENGINE = InnoDB

--;; Scratch rows for restoring ROW_COUNT() when a routine returns; see dbg_leave.
CREATE TABLE IF NOT EXISTS dbg_touch (
  id   INT     NOT NULL,
  flip TINYINT NOT NULL DEFAULT 0,
  PRIMARY KEY (id)
) ENGINE = MyISAM

-- ============================================================
--  Hooks. All run with the invoker's privileges and do nothing when the
--  connection is not being debugged (@__dbx_dbg_sid is NULL).
-- ============================================================

--;; Returns the depth of a frame that is entered now: one below the current one.
DROP FUNCTION IF EXISTS dbg_depth

--;;
CREATE FUNCTION dbg_depth() RETURNS INT
  NO SQL
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
BEGIN
  RETURN IFNULL(@__dbx_dbg_d, 0) + 1;
END

--;; Records that a routine was entered at the given depth. The routine it was called
--;; from is the frame above, and the last statement checked on this connection is the
--;; call: its frame is made to say so, which is what the call stack shows.
DROP PROCEDURE IF EXISTS dbg_enter

--;;
CREATE PROCEDURE dbg_enter(IN p_depth INT, IN p_unit INT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  REPLACE INTO dbg_frame (sid, depth, unit, stmt) VALUES (v_sid, p_depth, p_unit, -1);
  DELETE FROM dbg_frame WHERE sid = v_sid AND depth > p_depth;
  UPDATE dbg_frame
     SET unit = @__dbx_dbg_u, stmt = @__dbx_dbg_s
   WHERE sid = v_sid AND depth = p_depth - 1;
END main

--;; Says through @__dbx_dbg_w whether execution should stop before this statement.
DROP PROCEDURE IF EXISTS dbg_check

--;;
CREATE PROCEDURE dbg_check(IN p_depth INT, IN p_unit INT, IN p_stmt INT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET @__dbx_dbg_w := 0;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  -- Remember where we are, so that a routine entered from here starts one level deeper
  -- and its frame above says that it was called from this statement.
  SET @__dbx_dbg_d := p_depth;
  SET @__dbx_dbg_u := p_unit, @__dbx_dbg_s := p_stmt;
  SET @__dbx_dbg_ld := 0, @__dbx_dbg_fn_stack := '';
  SELECT COUNT(*) INTO @__dbx_dbg_w
    FROM dbg_session s
    LEFT JOIN dbg_breakpoint b
      ON b.sid = s.sid AND b.unit = p_unit AND b.stmt = p_stmt AND b.enabled = 1
   WHERE s.sid = v_sid
     AND s.state = 1
     AND (b.sid IS NOT NULL
          OR s.mode = 1
          OR (s.mode = 2 AND p_depth <= s.anchor)
          OR (s.mode = 3 AND p_depth < s.anchor)
          OR (s.mode = 4 AND s.unit = p_unit AND s.stmt = p_stmt));
END main

--;; Executes a pending target-connection read-only eval request (zero result sets) so
--;; watches and table previews can read session TEMPORARY TABLEs and real @@session.* vars.
DROP PROCEDURE IF EXISTS dbg_run_target_eval

--;;
CREATE PROCEDURE dbg_run_target_eval(IN p_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_seq      INT DEFAULT NULL;
  DECLARE v_sql      MEDIUMTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT NULL;
  DECLARE v_err      VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT NULL;
  DECLARE v_failed   TINYINT DEFAULT 0;
  DECLARE v_old_gcl  BIGINT DEFAULT NULL;
  DECLARE CONTINUE HANDLER FOR NOT FOUND BEGIN END;

  SELECT seq, sql_text INTO v_seq, v_sql
    FROM dbg_eval_req
   WHERE sid = p_sid AND seq > IFNULL(@__dbx_dbg_ev_seq, 0)
   ORDER BY seq
   LIMIT 1;

  IF v_seq IS NULL THEN
    LEAVE main;
  END IF;

  SET @__dbx_dbg_ev_seq := v_seq;
  SET @__dbx_dbg_ev_val := CAST(NULL AS CHAR);
  SET @__dbx_dbg_ev_sql := v_sql;
  SET v_old_gcl := @@SESSION.group_concat_max_len;

  BEGIN
    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION
    BEGIN
      GET DIAGNOSTICS CONDITION 1 v_err = MESSAGE_TEXT;
      SET v_failed := 1;
    END;
    IF v_old_gcl < 1048576 AND LOCATE('GROUP_CONCAT(', v_sql) > 0 THEN
      SET SESSION group_concat_max_len = 1048576;
    END IF;
    PREPARE __dbx_dbg_ev_stmt FROM @__dbx_dbg_ev_sql;
    EXECUTE __dbx_dbg_ev_stmt;
    DEALLOCATE PREPARE __dbx_dbg_ev_stmt;
  END;

  BEGIN
    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN END;
    SET SESSION group_concat_max_len = v_old_gcl;
  END;

  IF v_failed = 1 THEN
    REPLACE INTO dbg_eval_res (sid, seq, status, is_null, result_text, error_msg)
      VALUES (p_sid, v_seq, 2, 1, NULL, IFNULL(v_err, 'Target evaluation failed'));
  ELSE
    REPLACE INTO dbg_eval_res (sid, seq, status, is_null, result_text, error_msg)
      VALUES (p_sid, v_seq, 1, IF(@__dbx_dbg_ev_val IS NULL, 1, 0), @__dbx_dbg_ev_val, NULL);
  END IF;
END main

--;; Hands control to the debugger and waits until it hands it back.
--;; Supports mode = 9 in-place target-connection eval without leaving the paused stack frame.
DROP PROCEDURE IF EXISTS dbg_park

--;;
CREATE PROCEDURE dbg_park()
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid   CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  DECLARE v_got   INT DEFAULT NULL;
  DECLARE v_secs  INT DEFAULT 3600;
  DECLARE v_mode  TINYINT DEFAULT 0;
  DECLARE v_held  VARCHAR(80) DEFAULT '';
  DECLARE v_other VARCHAR(80) DEFAULT '';
  SET v_sid := @__dbx_dbg_sid;

  SELECT park_secs INTO v_secs FROM dbg_session WHERE sid = v_sid;

  park_loop: LOOP
    SET v_held  := CONCAT('dbxdbg.', v_sid, '.', @__dbx_dbg_lock);
    SET v_other := CONCAT('dbxdbg.', v_sid, '.', IF(@__dbx_dbg_lock = 'a', 'b', 'a'));

    -- Only the connection that holds one of two named locks may run. It gives up control
    -- by swapping to the other lock, which the other connection holds meanwhile.
    DO RELEASE_LOCK(v_held);
    SELECT GET_LOCK(v_other, IFNULL(v_secs, 3600)) INTO v_got;

    IF v_got IS NULL OR v_got = 0 THEN
      -- The debugger did not answer in time: stop debugging this connection and let the
      -- debugger see that execution will not stop again.
      REPLACE INTO dbg_target_state (sid, state, target_conn_id) VALUES (v_sid, 3, CONNECTION_ID());
      SET @__dbx_dbg_sid := NULL;
      LEAVE park_loop;
    END IF;

    SET @__dbx_dbg_lock := IF(@__dbx_dbg_lock = 'a', 'b', 'a');
    -- The debugger holds a third lock for as long as the session lives. If that lock is
    -- gone, the debugger's connection was lost and control came back by accident.
    IF IS_USED_LOCK(CONCAT('dbxdbg.', v_sid, '.alive')) IS NULL THEN
      REPLACE INTO dbg_target_state (sid, state, target_conn_id) VALUES (v_sid, 3, CONNECTION_ID());
      SET @__dbx_dbg_sid := NULL;
      LEAVE park_loop;
    END IF;

    SET v_mode := 0;
    SELECT mode INTO v_mode FROM dbg_session WHERE sid = v_sid;
    IF v_mode <> 9 THEN
      LEAVE park_loop;
    END IF;

    CALL dbg_run_target_eval(v_sid);
  END LOOP park_loop;
END main

--;; Stops before a statement: records the position, the error if there was one and the
--;; variables in scope, then parks. p_catchable tells whether a handler of the routine
--;; would catch an error raised here; with pause_error = 0 such errors are not stopped at.
DROP PROCEDURE IF EXISTS dbg_pause

--;;
CREATE PROCEDURE dbg_pause(
  IN p_depth INT, IN p_unit INT, IN p_stmt INT,
  IN p_errno INT, IN p_sqlstate VARCHAR(5), IN p_message VARCHAR(128), IN p_catchable TINYINT,
  IN p_name01 VARCHAR(64), IN p_value01 LONGBLOB,
  IN p_name02 VARCHAR(64), IN p_value02 LONGBLOB,
  IN p_name03 VARCHAR(64), IN p_value03 LONGBLOB,
  IN p_name04 VARCHAR(64), IN p_value04 LONGBLOB,
  IN p_name05 VARCHAR(64), IN p_value05 LONGBLOB,
  IN p_name06 VARCHAR(64), IN p_value06 LONGBLOB,
  IN p_name07 VARCHAR(64), IN p_value07 LONGBLOB,
  IN p_name08 VARCHAR(64), IN p_value08 LONGBLOB,
  IN p_name09 VARCHAR(64), IN p_value09 LONGBLOB,
  IN p_name10 VARCHAR(64), IN p_value10 LONGBLOB,
  IN p_name11 VARCHAR(64), IN p_value11 LONGBLOB,
  IN p_name12 VARCHAR(64), IN p_value12 LONGBLOB,
  IN p_name13 VARCHAR(64), IN p_value13 LONGBLOB,
  IN p_name14 VARCHAR(64), IN p_value14 LONGBLOB,
  IN p_name15 VARCHAR(64), IN p_value15 LONGBLOB,
  IN p_name16 VARCHAR(64), IN p_value16 LONGBLOB,
  IN p_name17 VARCHAR(64), IN p_value17 LONGBLOB,
  IN p_name18 VARCHAR(64), IN p_value18 LONGBLOB,
  IN p_name19 VARCHAR(64), IN p_value19 LONGBLOB,
  IN p_name20 VARCHAR(64), IN p_value20 LONGBLOB,
  IN p_name21 VARCHAR(64), IN p_value21 LONGBLOB,
  IN p_name22 VARCHAR(64), IN p_value22 LONGBLOB,
  IN p_name23 VARCHAR(64), IN p_value23 LONGBLOB,
  IN p_name24 VARCHAR(64), IN p_value24 LONGBLOB)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid  CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  DECLARE v_stop TINYINT DEFAULT 1;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;

  IF p_errno IS NOT NULL THEN
    SELECT IF(p_catchable = 1, s.pause_error, 1) INTO v_stop
      FROM dbg_session s
     WHERE s.sid = v_sid AND s.state = 1;
  END IF;
  IF IFNULL(v_stop, 0) = 0 THEN
    LEAVE main;
  END IF;

  SET @__dbx_dbg_lid := LAST_INSERT_ID();
  REPLACE INTO dbg_frame (sid, depth, unit, stmt, is_error, error_code, sql_state, message)
    VALUES (v_sid, p_depth, p_unit, p_stmt, IF(p_errno IS NULL, 0, 1), p_errno, p_sqlstate, p_message);
  -- Frames below this depth have been left, by returning or because an error unwound them.
  DELETE FROM dbg_frame WHERE sid = v_sid AND depth > p_depth;
  DELETE FROM dbg_variable WHERE sid = v_sid AND depth >= p_depth;
  INSERT INTO dbg_variable (sid, depth, seq, name, value)
    SELECT v_sid, p_depth,  1, p_name01, p_value01 FROM DUAL WHERE p_name01 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  2, p_name02, p_value02 FROM DUAL WHERE p_name02 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  3, p_name03, p_value03 FROM DUAL WHERE p_name03 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  4, p_name04, p_value04 FROM DUAL WHERE p_name04 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  5, p_name05, p_value05 FROM DUAL WHERE p_name05 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  6, p_name06, p_value06 FROM DUAL WHERE p_name06 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  7, p_name07, p_value07 FROM DUAL WHERE p_name07 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  8, p_name08, p_value08 FROM DUAL WHERE p_name08 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth,  9, p_name09, p_value09 FROM DUAL WHERE p_name09 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 10, p_name10, p_value10 FROM DUAL WHERE p_name10 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 11, p_name11, p_value11 FROM DUAL WHERE p_name11 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 12, p_name12, p_value12 FROM DUAL WHERE p_name12 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 13, p_name13, p_value13 FROM DUAL WHERE p_name13 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 14, p_name14, p_value14 FROM DUAL WHERE p_name14 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 15, p_name15, p_value15 FROM DUAL WHERE p_name15 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 16, p_name16, p_value16 FROM DUAL WHERE p_name16 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 17, p_name17, p_value17 FROM DUAL WHERE p_name17 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 18, p_name18, p_value18 FROM DUAL WHERE p_name18 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 19, p_name19, p_value19 FROM DUAL WHERE p_name19 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 20, p_name20, p_value20 FROM DUAL WHERE p_name20 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 21, p_name21, p_value21 FROM DUAL WHERE p_name21 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 22, p_name22, p_value22 FROM DUAL WHERE p_name22 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 23, p_name23, p_value23 FROM DUAL WHERE p_name23 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, 24, p_name24, p_value24 FROM DUAL WHERE p_name24 IS NOT NULL;

  REPLACE INTO dbg_target_state (sid, state) VALUES (v_sid, 2);
  CALL dbg_park();
  IF @__dbx_dbg_sid IS NULL THEN
    LEAVE main;
  END IF;
  REPLACE INTO dbg_target_state (sid, state) VALUES (v_sid, 1);
END main

--;; Begins a pause in engine 0.2.0: decides whether to stop (honoring pause_error),
--;; writes the frame row, clears stale child frames/variables/overrides, and reports
--;; through @__dbx_dbg_stop whether variable batches and parking should follow.
DROP PROCEDURE IF EXISTS dbg_frame_begin

--;;
CREATE PROCEDURE dbg_frame_begin(
  IN p_depth INT, IN p_unit INT, IN p_stmt INT,
  IN p_errno INT, IN p_sqlstate VARCHAR(5), IN p_message VARCHAR(128), IN p_catchable TINYINT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid  CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  DECLARE v_stop TINYINT DEFAULT 1;
  SET @__dbx_dbg_stop := 0;
  SET @__dbx_dbg_ov := 0;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;

  IF p_errno IS NOT NULL THEN
    SELECT IF(p_catchable = 1, s.pause_error, 1) INTO v_stop
      FROM dbg_session s
     WHERE s.sid = v_sid AND s.state = 1;
  END IF;
  IF IFNULL(v_stop, 0) = 0 THEN
    LEAVE main;
  END IF;

  SET @__dbx_dbg_stop := 1;
  SET @__dbx_dbg_lid := LAST_INSERT_ID();
  REPLACE INTO dbg_frame (sid, depth, unit, stmt, is_error, error_code, sql_state, message)
    VALUES (v_sid, p_depth, p_unit, p_stmt, IF(p_errno IS NULL, 0, 1), p_errno, p_sqlstate, p_message);
  DELETE FROM dbg_frame WHERE sid = v_sid AND depth > p_depth;
  DELETE FROM dbg_variable WHERE sid = v_sid AND depth >= p_depth;
END main

--;; Clears stored variables for one frame before snapshotting a caller frame prior to CALL.
DROP PROCEDURE IF EXISTS dbg_frame_vars_clear

--;;
CREATE PROCEDURE dbg_frame_vars_clear(IN p_depth INT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  DELETE FROM dbg_variable WHERE sid = v_sid AND depth = p_depth;
END main

--;; Writes up to 16 variables for a frame, starting at sequence p_base + 1.
--;; Calling it repeatedly lifts the fixed variable limit completely.
DROP PROCEDURE IF EXISTS dbg_var_batch

--;;
CREATE PROCEDURE dbg_var_batch(
  IN p_depth INT, IN p_base INT,
  IN p_n01 VARCHAR(64), IN p_v01 LONGBLOB,
  IN p_n02 VARCHAR(64), IN p_v02 LONGBLOB,
  IN p_n03 VARCHAR(64), IN p_v03 LONGBLOB,
  IN p_n04 VARCHAR(64), IN p_v04 LONGBLOB,
  IN p_n05 VARCHAR(64), IN p_v05 LONGBLOB,
  IN p_n06 VARCHAR(64), IN p_v06 LONGBLOB,
  IN p_n07 VARCHAR(64), IN p_v07 LONGBLOB,
  IN p_n08 VARCHAR(64), IN p_v08 LONGBLOB,
  IN p_n09 VARCHAR(64), IN p_v09 LONGBLOB,
  IN p_n10 VARCHAR(64), IN p_v10 LONGBLOB,
  IN p_n11 VARCHAR(64), IN p_v11 LONGBLOB,
  IN p_n12 VARCHAR(64), IN p_v12 LONGBLOB,
  IN p_n13 VARCHAR(64), IN p_v13 LONGBLOB,
  IN p_n14 VARCHAR(64), IN p_v14 LONGBLOB,
  IN p_n15 VARCHAR(64), IN p_v15 LONGBLOB,
  IN p_n16 VARCHAR(64), IN p_v16 LONGBLOB)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  REPLACE INTO dbg_variable (sid, depth, seq, name, value)
    SELECT v_sid, p_depth, p_base +  1, p_n01, p_v01 FROM DUAL WHERE p_n01 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  2, p_n02, p_v02 FROM DUAL WHERE p_n02 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  3, p_n03, p_v03 FROM DUAL WHERE p_n03 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  4, p_n04, p_v04 FROM DUAL WHERE p_n04 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  5, p_n05, p_v05 FROM DUAL WHERE p_n05 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  6, p_n06, p_v06 FROM DUAL WHERE p_n06 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  7, p_n07, p_v07 FROM DUAL WHERE p_n07 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  8, p_n08, p_v08 FROM DUAL WHERE p_n08 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base +  9, p_n09, p_v09 FROM DUAL WHERE p_n09 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 10, p_n10, p_v10 FROM DUAL WHERE p_n10 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 11, p_n11, p_v11 FROM DUAL WHERE p_n11 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 12, p_n12, p_v12 FROM DUAL WHERE p_n12 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 13, p_n13, p_v13 FROM DUAL WHERE p_n13 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 14, p_n14, p_v14 FROM DUAL WHERE p_n14 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 15, p_n15, p_v15 FROM DUAL WHERE p_n15 IS NOT NULL
    UNION ALL SELECT v_sid, p_depth, p_base + 16, p_n16, p_v16 FROM DUAL WHERE p_n16 IS NOT NULL;
END main

--;; Parks the routine after variable batches have been recorded. When resumed, sets
--;; @__dbx_dbg_ov to the number of pending variable overrides for this frame.
DROP PROCEDURE IF EXISTS dbg_pause_park

--;;
CREATE PROCEDURE dbg_pause_park(IN p_depth INT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET @__dbx_dbg_ov := 0;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  REPLACE INTO dbg_target_state (sid, state) VALUES (v_sid, 2);
  CALL dbg_park();
  IF @__dbx_dbg_sid IS NULL THEN
    LEAVE main;
  END IF;
  REPLACE INTO dbg_target_state (sid, state) VALUES (v_sid, 1);
  SELECT COUNT(*) INTO @__dbx_dbg_ov
    FROM dbg_override
   WHERE sid = v_sid AND depth = p_depth AND seq > IFNULL(@__dbx_dbg_ov_seq, 0);
END main

--;; Reads one pending variable override for the current frame.
DROP PROCEDURE IF EXISTS dbg_read_override

--;;
CREATE PROCEDURE dbg_read_override(
  IN p_depth INT,
  IN p_name VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci,
  OUT p_found TINYINT,
  OUT p_value LONGTEXT CHARACTER SET utf8mb4)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid  CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  DECLARE v_null TINYINT DEFAULT 0;
  DECLARE v_cnt  INT DEFAULT 0;
  SET p_found := 0, p_value := NULL;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  SELECT COUNT(*) INTO v_cnt
    FROM dbg_override
   WHERE sid = v_sid AND depth = p_depth AND name = p_name;
  IF v_cnt > 0 THEN
    SELECT is_null, value INTO v_null, p_value
      FROM dbg_override
     WHERE sid = v_sid AND depth = p_depth AND name = p_name
     LIMIT 1;
    IF v_null = 1 THEN
      SET p_value := NULL;
    END IF;
    SET p_found := 1;
  END IF;
END main

--;; Pops one pending variable override for the current frame and updates @__dbx_dbg_ov
--;; with the remaining count. Lets instrumented routines apply overrides via a compact
--;; WHILE + CASE loop instead of per-variable CALL statements.
DROP PROCEDURE IF EXISTS dbg_pop_override

--;;
CREATE PROCEDURE dbg_pop_override(
  IN p_depth INT,
  OUT p_name VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci,
  OUT p_value LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid  CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  DECLARE v_seq  INT DEFAULT NULL;
  DECLARE v_null TINYINT DEFAULT 0;
  DECLARE CONTINUE HANDLER FOR NOT FOUND BEGIN END;
  SET p_name := NULL, p_value := NULL, @__dbx_dbg_ov := 0;
  SET v_sid := @__dbx_dbg_sid;
  IF v_sid IS NULL THEN
    LEAVE main;
  END IF;
  SELECT seq, name, is_null, value INTO v_seq, p_name, v_null, p_value
    FROM dbg_override
   WHERE sid = v_sid AND depth = p_depth AND seq > IFNULL(@__dbx_dbg_ov_seq, 0)
   ORDER BY seq
   LIMIT 1;
  IF v_seq IS NOT NULL THEN
    SET @__dbx_dbg_ov_seq := v_seq;
    IF v_null = 1 THEN
      SET p_value := NULL;
    END IF;
    SELECT COUNT(*) INTO @__dbx_dbg_ov
      FROM dbg_override
     WHERE sid = v_sid AND depth = p_depth AND seq > @__dbx_dbg_ov_seq;
  END IF;
END main

--;; Called when a routine returns. The hook statements replaced what the caller would
--;; read from ROW_COUNT(), so the row count of the routine's last own statement is
--;; reproduced by updating that many rows of the scratch table.
DROP PROCEDURE IF EXISTS dbg_leave

--;;
CREATE PROCEDURE dbg_leave(IN p_depth INT)
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v_sid CHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
  SET v_sid := @__dbx_dbg_sid;
  IF @__dbx_dbg_rc > 0 THEN
    UPDATE dbg_touch SET flip = 1 - flip WHERE id <= @__dbx_dbg_rc;
  END IF;
  IF v_sid IS NOT NULL THEN
    DELETE FROM dbg_frame WHERE sid = v_sid AND depth >= p_depth;
    DELETE FROM dbg_variable WHERE sid = v_sid AND depth >= p_depth;
    IF p_depth <= 1 THEN
      -- The debugged routine itself has finished: give up the lock for good.
      DO RELEASE_LOCK(CONCAT('dbxdbg.', v_sid, '.', @__dbx_dbg_lock));
      IF IS_USED_LOCK(CONCAT('dbxdbg.', v_sid, '.claim')) = CONNECTION_ID() THEN
        REPLACE INTO dbg_target_state (sid, state, target_conn_id) VALUES (v_sid, 3, CONNECTION_ID());
        DO RELEASE_LOCK(CONCAT('dbxdbg.', v_sid, '.claim'));
        SET @__dbx_dbg_sid := NULL;
      END IF;
    END IF;
  END IF;
END main

--;; Fills the scratch table when the engine is first installed; dropped again right after.
DROP PROCEDURE IF EXISTS dbg_seed_touch

--;;
CREATE PROCEDURE dbg_seed_touch()
  SQL SECURITY INVOKER
  COMMENT 'dbx-mysql-debugger'
main: BEGIN
  DECLARE v INT DEFAULT 1;
  WHILE v <= 1000 DO
    INSERT IGNORE INTO dbg_touch (id) VALUES (v);
    SET v = v + 1;
  END WHILE;
END main

--;;
CALL dbg_seed_touch()

--;;
DROP PROCEDURE dbg_seed_touch
