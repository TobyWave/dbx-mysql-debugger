-- Seed objects for the throwaway sandbox servers used by the sidecar tests.
-- Apply it with the mysql command line client (it needs DELIMITER), once per server:
--   mysql -h 127.0.0.1 -P 33906 -u root --default-character-set=utf8mb4 < backend/tests/fixtures/seed-sandbox.sql
CREATE DATABASE IF NOT EXISTS dbg_demo CHARACTER SET utf8mb4;
USE dbg_demo;

CREATE TABLE IF NOT EXISTS account (
  id INT PRIMARY KEY,
  name VARCHAR(50) NOT NULL,
  balance DECIMAL(12, 2) NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS audit (
  id INT AUTO_INCREMENT PRIMARY KEY,
  note VARCHAR(200),
  changed_at DATETIME DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS entry_log (
  id INT AUTO_INCREMENT PRIMARY KEY,
  label VARCHAR(50)
) ENGINE = MyISAM;

DELETE FROM account;
INSERT INTO account VALUES (1, 'alice', 100.00), (2, 'bob', 250.50), (3, 'carol', 0.00);
DELETE FROM audit;

DROP PROCEDURE IF EXISTS transfer;
DROP PROCEDURE IF EXISTS nested_caller;
DROP PROCEDURE IF EXISTS insert_then_rollback;
DROP PROCEDURE IF EXISTS handler_demo;
DROP PROCEDURE IF EXISTS report_demo;
DROP FUNCTION IF EXISTS total_balance;
DROP FUNCTION IF EXISTS add_pct;
DROP TRIGGER IF EXISTS trg_account_audit;

DELIMITER $$

CREATE PROCEDURE transfer(IN from_id INT, IN to_id INT, IN amount DECIMAL(12, 2))
BEGIN
  DECLARE v_balance DECIMAL(12, 2);
  DECLARE v_note VARCHAR(200);

  -- keep the two updates atomic
  SELECT balance INTO v_balance FROM account WHERE id = from_id;
  IF v_balance < amount THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'insufficient funds';
  END IF;

  UPDATE account SET balance = balance - amount WHERE id = from_id;
  UPDATE account SET balance = balance + amount WHERE id = to_id;
  SET v_note = CONCAT('moved ', amount, ' from ', from_id, ' to ', to_id);
  INSERT INTO audit (note) VALUES (v_note);
END$$

CREATE PROCEDURE nested_caller(IN base INT, OUT result INT)
BEGIN
  DECLARE step INT DEFAULT 0;
  SET step = base * 2;
  SELECT add_pct(step, 10) INTO result;
  WHILE result < 100 DO
    SET result = result + add_pct(step, 10);
  END WHILE;
END$$

CREATE PROCEDURE insert_then_rollback()
BEGIN
  DECLARE EXIT HANDLER FOR SQLEXCEPTION
  BEGIN
    ROLLBACK;
    RESIGNAL;
  END;

  START TRANSACTION;
  INSERT INTO account VALUES (90, 'temp', 1.00);
  UPDATE account SET balance = balance + 5 WHERE id = 1;
  ROLLBACK;
END$$

CREATE PROCEDURE handler_demo()
BEGIN
  DECLARE done INT DEFAULT 0;
  DECLARE v_name VARCHAR(50);
  DECLARE cur CURSOR FOR SELECT name FROM account ORDER BY id;
  DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;
  DECLARE CONTINUE HANDLER FOR SQLEXCEPTION
  BEGIN
    INSERT INTO audit (note) VALUES ('handled error');
  END;

  OPEN cur;
  read_loop: LOOP
    FETCH cur INTO v_name;
    IF done = 1 THEN
      LEAVE read_loop;
    END IF;
    INSERT INTO entry_log (label) VALUES (v_name);
  END LOOP;
  CLOSE cur;
END$$

CREATE FUNCTION total_balance() RETURNS DECIMAL(12, 2)
  DETERMINISTIC
  READS SQL DATA
BEGIN
  DECLARE total DECIMAL(12, 2);
  SELECT SUM(balance) INTO total FROM account;
  RETURN total;
END$$

-- Has an output parameter and returns a result set: for seeing both in the workbench.
CREATE PROCEDURE report_demo(IN p_min DECIMAL(12, 2), OUT p_count INT)
BEGIN
  DECLARE v_total DECIMAL(12, 2);
  SELECT COUNT(*), SUM(balance) INTO p_count, v_total FROM account WHERE balance >= p_min;
  SELECT id, name, balance FROM account WHERE balance >= p_min ORDER BY id;
  SET p_count = p_count + 0;
END$$

CREATE FUNCTION add_pct(value DECIMAL(12, 2), pct INT) RETURNS DECIMAL(12, 2)
  DETERMINISTIC
  NO SQL
BEGIN
  RETURN value * (1 + pct / 100);
END$$

CREATE TRIGGER trg_account_audit AFTER UPDATE ON account FOR EACH ROW
BEGIN
  INSERT INTO audit (note) VALUES (CONCAT('account ', NEW.id, ' -> ', NEW.balance));
END$$

DELIMITER ;
