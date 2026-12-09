/**
 * MySQL text as the source pane shows it: cut into the pieces that each get a colour of
 * their own, and told apart from the pieces that lead to the definition of what they
 * name. It reads the text piece by piece and is no parser: a word coloured wrong here and
 * there costs nothing, and nothing is executed.
 */

/** A kind of text. Each has a colour of its own but `text`, which has none. */
export type TokenKind =
  | "keyword" | "type" | "function" | "variable" | "string" | "number" | "comment"
  | "userVariable" | "systemVariable" | "identifier" | "text";

/** An object of the server as a name in the source can be told from another: by kind, database and name. */
export interface Named {
  kind: string;
  database: string;
  name: string;
}

/** An object of the server that a name in the source can lead to. */
export interface ObjectRef extends Named {
  kind: "PROCEDURE" | "FUNCTION" | "TABLE" | "VIEW";
}

/** What the server has, by database and name, compared ignoring case. */
export interface ObjectIndex {
  /** A procedure or a function; null when the database has none of that name. */
  routine(database: string, name: string): ObjectRef | null;
  /** A table or a view; null when the database has none of that name. */
  table(database: string, name: string): ObjectRef | null;
}

/** A run of text of one kind. One with a `ref` names an object and leads to it. */
export interface Segment {
  kind: TokenKind;
  text: string;
  ref?: ObjectRef;
  /** For trigger row references like `NEW.balance` / `OLD.balance`, normalized lowercase name. */
  rowVar?: string;
}

/** The text of one line, from its first character to its last. */
export type Line = Segment[];

interface Member {
  name: string;
  type?: string;
}

/** Names of the server's objects, for finding what a name in the source names. */
export function indexObjects(objects: { routines: Record<string, Member[]>; tables?: Record<string, Member[]> }): ObjectIndex {
  const routines = new Map<string, ObjectRef>();
  const tables = new Map<string, ObjectRef>();
  const add = (to: Map<string, ObjectRef>, database: string, member: Member, kind: ObjectRef["kind"]) =>
    to.set(`${database}\u0000${member.name}`.toLowerCase(), { kind, database, name: member.name });
  for (const [database, list] of Object.entries(objects.routines)) {
    for (const routine of list) add(routines, database, routine, routine.type === "FUNCTION" ? "FUNCTION" : "PROCEDURE");
  }
  for (const [database, list] of Object.entries(objects.tables ?? {})) {
    for (const table of list) add(tables, database, table, table.type === "VIEW" ? "VIEW" : "TABLE");
  }
  const find = (inMap: Map<string, ObjectRef>, database: string, name: string) => inMap.get(`${database}\u0000${name}`.toLowerCase()) ?? null;
  return {
    routine: (database, name) => find(routines, database, name),
    table: (database, name) => find(tables, database, name),
  };
}

export function sameRef(left: Named | null | undefined, right: Named | null | undefined): boolean {
  return !!left && !!right && left.kind === right.kind && left.database === right.database && left.name === right.name;
}

// ------------------------------------------------------------ reading the text

type LexemeKind = "word" | "quoted" | "number" | "string" | "user" | "system" | "symbol" | "comment";

interface Lexeme {
  kind: LexemeKind;
  text: string;
  start: number;
  upper: string;
}

/** Operators of more than one character, read as one symbol. */
const OPERATORS = ["<=>", "->>", ":=", "<>", "<=", ">=", "!=", "<<", ">>", "&&", "||", "->", "=>"];

function isSpace(code: number): boolean {
  return code === 32 || (code >= 9 && code <= 13) || code === 0xa0 || code === 0xfeff || code === 0x2028 || code === 0x2029 || code === 0x3000;
}

function isDigit(code: number): boolean {
  return code >= 48 && code <= 57;
}

function isNameCharacter(code: number): boolean {
  return (code >= 48 && code <= 57) || (code >= 65 && code <= 90) || (code >= 97 && code <= 122) || code === 95 || code === 36 || code >= 0x80;
}

function endOfName(source: string, start: number): number {
  let index = start;
  while (index < source.length && isNameCharacter(source.charCodeAt(index))) index++;
  return index;
}

/**
 * Reads the text into words, names, literals, comments and symbols. Whitespace is left
 * out; what is between two pieces is whitespace. MySQL's three comment styles, doubled
 * quote characters inside names and literals, and backslash escapes in literals are read
 * the way the server reads them.
 * @param ansiQuotes Whether a double-quoted name is a name and not a literal: so it is when the routine was created with ANSI_QUOTES.
 */
function read(source: string, ansiQuotes: boolean): Lexeme[] {
  const lexemes: Lexeme[] = [];
  let index = 0;

  /** Consumes a quoted name, or a literal, up to its closing quote; the quote doubled inside stands for one. */
  const scanQuoted = (): void => {
    const quote = source.charCodeAt(index);
    index++;
    while (index < source.length) {
      if (source.charCodeAt(index) !== quote) {
        index++;
        continue;
      }
      index++;
      if (source.charCodeAt(index) !== quote) break;
      index++;
    }
  };

  /** Consumes a literal, in which a backslash escapes the next character. */
  const scanLiteral = (): void => {
    const quote = source.charCodeAt(index);
    index++;
    while (index < source.length) {
      const code = source.charCodeAt(index);
      if (code === 92) {
        index += 2;
        continue;
      }
      index++;
      if (code === quote) {
        if (source.charCodeAt(index) !== quote) break;
        index++;
      }
    }
  };

  /** Consumes a number: digits, a fraction and an exponent; also hexadecimal and bit literals. */
  const scanNumber = (): void => {
    const first = source[index];
    if (first === "0" && (source[index + 1] === "x" || source[index + 1] === "X" || source[index + 1] === "b" || source[index + 1] === "B")) {
      index += 2;
      while (index < source.length && isNameCharacter(source.charCodeAt(index))) index++;
      return;
    }
    if (source.charCodeAt(index) === 46) index++;
    while (index < source.length && isDigit(source.charCodeAt(index))) index++;
    if (source.charCodeAt(index) === 46 && isDigit(source.charCodeAt(index + 1))) {
      index++;
      while (index < source.length && isDigit(source.charCodeAt(index))) index++;
    }
    const exponent = source[index];
    if (exponent === "e" || exponent === "E") {
      let probe = index + 1;
      if (source[probe] === "+" || source[probe] === "-") probe++;
      if (isDigit(source.charCodeAt(probe))) {
        index = probe + 1;
        while (index < source.length && isDigit(source.charCodeAt(index))) index++;
      }
    }
  };

  while (index < source.length) {
    const code = source.charCodeAt(index);
    if (isSpace(code)) {
      index++;
      continue;
    }
    const start = index;
    const after = index + 1 < source.length ? source.charCodeAt(index + 1) : NaN;
    const later = index + 2 < source.length ? source.charCodeAt(index + 2) : NaN;
    let kind: LexemeKind;
    if (code === 35 || (code === 45 && after === 45 && (Number.isNaN(later) || isSpace(later) || later < 32))) {
      // A comment to the end of the line: # or -- followed by whitespace or a control character.
      while (index < source.length && source.charCodeAt(index) !== 10) index++;
      kind = "comment";
    } else if (code === 47 && after === 42) {
      const close = source.indexOf("*/", index + 2);
      index = close < 0 ? source.length : close + 2;
      kind = "comment";
    } else if (code === 96 || (code === 34 && ansiQuotes)) {
      scanQuoted();
      kind = "quoted";
    } else if (code === 34 || code === 39) {
      scanLiteral();
      kind = "string";
    } else if (code === 64) {
      index++;
      if (source.charCodeAt(index) === 64) {
        index++;
        kind = "system";
      } else {
        kind = "user";
      }
      const quote = index < source.length ? source.charCodeAt(index) : NaN;
      if (quote === 96 || (quote === 34 && ansiQuotes)) scanQuoted();
      else if (quote === 34 || quote === 39) scanLiteral();
      else index = endOfName(source, index);
      // A system variable is written with its scope: @@global.max_connections.
      if (kind === "system" && source.charCodeAt(index) === 46) index = endOfName(source, index + 1);
    } else if (isDigit(code) || (code === 46 && isDigit(after))) {
      scanNumber();
      kind = "number";
    } else if (isNameCharacter(code)) {
      index = endOfName(source, index);
      kind = "word";
    } else {
      index += OPERATORS.find((operator) => source.startsWith(operator, index))?.length ?? 1;
      kind = "symbol";
    }
    const text = source.slice(start, index);
    lexemes.push({ kind, text, start, upper: kind === "word" ? text.toUpperCase() : "" });
  }
  return lexemes;
}

// ------------------------------------------------------------ kinds of words

/**
 * Words that are part of the language's shape. The reserved words are all here, and of
 * the others those that say what a statement does. Words that are as likely to be a name
 * (`status`, `type`, `comment`) are left out: coloured as a keyword, they would be wrong
 * more often than right.
 */
const KEYWORDS = new Set((
  "ACCESSIBLE ADD ALL ALTER ANALYZE AND AS ASC ASENSITIVE BEFORE BETWEEN BIGINT BINARY BLOB BOTH BY CALL CASCADE CASE CHANGE CHAR CHECK COLLATE"
  + " COLUMN CONDITION CONSTRAINT CONTINUE CONVERT CREATE CROSS CUBE CUME_DIST CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR"
  + " DATABASE DATABASES DAY_HOUR DAY_MICROSECOND DAY_MINUTE DAY_SECOND DEC DECIMAL DECLARE DEFAULT DELAYED DELETE DENSE_RANK DESC DESCRIBE"
  + " DETERMINISTIC DISTINCT DISTINCTROW DIV DO DOUBLE DROP DUAL EACH ELSE ELSEIF EMPTY ENCLOSED END ESCAPED EXCEPT EXIT EXPLAIN FALSE FETCH"
  + " FIRST_VALUE FLOAT FLOAT4 FLOAT8 FOR FORCE FOREIGN FROM FULLTEXT FUNCTION GENERATED GET GRANT GROUP GROUPING GROUPS HANDLER HAVING"
  + " HIGH_PRIORITY HOUR_MICROSECOND HOUR_MINUTE HOUR_SECOND IF IGNORE IN INDEX INFILE INNER INOUT INSENSITIVE INSERT INT INT1 INT2 INT3 INT4"
  + " INT8 INTEGER INTERVAL INTO IO_AFTER_GTIDS IO_BEFORE_GTIDS IS ITERATE JOIN JSON_TABLE KEY KEYS KILL LAG LAST_VALUE LATERAL LEAD LEADING"
  + " LEAVE LEFT LIKE LIMIT LINEAR LINES LOAD LOCALTIME LOCALTIMESTAMP LOCK LONG LONGBLOB LONGTEXT LOOP LOW_PRIORITY MASTER_BIND"
  + " MASTER_SSL_VERIFY_SERVER_CERT MATCH MAXVALUE MEDIUMBLOB MEDIUMINT MEDIUMTEXT MIDDLEINT MINUTE_MICROSECOND MINUTE_SECOND MOD MODIFIES"
  + " NATURAL NOT NO_WRITE_TO_BINLOG NTH_VALUE NTILE NULL NUMERIC OF ON OPTIMIZE OPTIMIZER_COSTS OPTION OPTIONALLY OR ORDER OUT OUTER OUTFILE"
  + " OVER PARTITION PERCENT_RANK PRECISION PRIMARY PROCEDURE PURGE RANGE RANK READ READS READ_WRITE REAL RECURSIVE REFERENCES REGEXP"
  + " RELEASE RENAME REPEAT REPLACE REQUIRE RESIGNAL RESTRICT RETURN REVOKE RIGHT RLIKE ROW ROWS ROW_NUMBER SCHEMA SCHEMAS SECOND_MICROSECOND"
  + " SELECT SECURITY SENSITIVE SEPARATOR SET SHOW SIGNAL SMALLINT SPATIAL SPECIFIC SQL SQLEXCEPTION SQLSTATE SQLWARNING SQL_BIG_RESULT"
  + " SQL_CALC_FOUND_ROWS SQL_SMALL_RESULT SSL STARTING STORED STRAIGHT_JOIN SYSTEM TABLE TERMINATED THEN TINYBLOB TINYINT TINYTEXT TO"
  + " TRAILING TRIGGER TRUE UNDO UNION UNIQUE UNLOCK UNSIGNED UPDATE USAGE USE USING UTC_DATE UTC_TIME UTC_TIMESTAMP VALUES VARBINARY VARCHAR"
  + " VARCHARACTER VARYING VIRTUAL WHEN WHERE WHILE WINDOW WITH WRITE XOR YEAR_MONTH ZEROFILL"
  // Not reserved: they say what a transaction, a declaration, a diagnostic or a definition is made of.
  + " AFTER ALGORITHM ASCII AUTO_INCREMENT AUTOCOMMIT BEGIN BODY CHARSET CLASS_ORIGIN CLOSE COLLATION COMMIT DEFINER DIAGNOSTICS DUPLICATE DUMPFILE"
  + " DYNAMIC ELSIF ENABLE ENGINE ENGINES EXCEPTION EXECUTE EXISTS FIELDS FIRST FLUSH GLOBAL INVOKER ISOLATION LANGUAGE LOCAL MESSAGE_TEXT MODIFY"
  + " MYSQL_ERRNO NO OFFLINE OPEN PACKAGE RETURNS RETURNED_SQLSTATE ROLLBACK SAVEPOINT SIGNED START STARTS STOP SUBCLASS_ORIGIN TRANSACTION UNBOUNDED"
  + " UNCOMMITTED UNDEFINED UNTIL VIEW WORK"
).split(" "));

/** Reserved words that name a data type: they are never a name of anything else. */
const TYPES = new Set((
  "BIGINT BLOB CHAR DEC DECIMAL DOUBLE FLOAT FLOAT4 FLOAT8 INT INT1 INT2 INT3 INT4 INT8 INTEGER LONG LONGBLOB LONGTEXT MEDIUMBLOB MEDIUMINT"
  + " MEDIUMTEXT NUMERIC REAL SMALLINT TINYBLOB TINYINT TINYTEXT VARBINARY VARCHAR VARCHARACTER"
).split(" "));

/** Data types that are not reserved, and so are as good a name of a column as a type: they are a type where a type is written. */
const TYPES_IN_PLACE = new Set((
  "BIT BOOL BOOLEAN CLOB DATE DATETIME ENUM GEOMETRY GEOMETRYCOLLECTION INET4 INET6 JSON LINESTRING MULTILINESTRING MULTIPOINT MULTIPOLYGON NCHAR NUMBER NVARCHAR"
  + " PLS_INTEGER POINT POLYGON SERIAL TEXT TIMESTAMP UUID VARCHAR2 VECTOR YEAR"
).split(" "));

/** What a type follows: the name of a parameter, of a variable declared, of what is cast, or of a column; and what starts a list of them. */
const BEFORE_A_NAME = new Set(["(", ",", "IN", "OUT", "INOUT", "DECLARE", "RETURNS", "AS"]);

/** After these a table or a view is named. */
const TABLE_WORDS = new Set(["FROM", "JOIN", "UPDATE", "INTO", "TABLE", "TRUNCATE", "REFERENCES", "USING"]);

/** What the word ON follows when a table is named after it. */
const BEFORE_ON_A_TABLE = new Set(["INDEX", "INSERT", "UPDATE", "DELETE"]);

/**
 * The names of the parameters of a routine and of the variables it declares, in lower
 * case. A parameter is a name right after `(`, `,`, IN, OUT or INOUT in the list that
 * follows the name of a procedure or a function; a variable is a name right after DECLARE,
 * or after a comma that follows one.
 */
function declaredNames(lexemes: Lexeme[]): Set<string> {
  const names = new Set<string>();
  const nameOf = (lexeme: Lexeme | undefined) => (lexeme?.kind === "word" || lexeme?.kind === "quoted" ? plainName(lexeme.text).toLowerCase() : null);
  const isRoutineWord = (lexeme: Lexeme | undefined) => lexeme?.upper === "PROCEDURE" || lexeme?.upper === "FUNCTION";

  // CREATE [DEFINER = ...] PROCEDURE|FUNCTION [schema.]name (parameters): the word comes
  // before any parenthesis, in the head of the statement.
  if (lexemes[0]?.upper === "CREATE" || lexemes[0]?.upper === "ALTER") {
    const head = lexemes.findIndex((lexeme, position) => position <= 12 && isRoutineWord(lexeme));
    const before = lexemes.slice(0, head < 0 ? undefined : head);
    if (head > 0 && !before.some((lexeme) => lexeme.text === "(")) {
      const name = lexemes[head + 2]?.text === "." ? head + 3 : head + 1;
      if (lexemes[name + 1]?.text === "(") {
        // A name that starts an item of the list, after ( or , at the list's own depth.
        let depth = 1;
        let atStart = true;
        for (let position = name + 2; depth > 0 && position < lexemes.length; position++) {
          const lexeme = lexemes[position];
          if (lexeme.kind === "symbol" && (lexeme.text === "(" || lexeme.text === ")")) {
            depth += lexeme.text === "(" ? 1 : -1;
          } else if (depth === 1 && lexeme.kind === "symbol" && lexeme.text === ",") {
            atStart = true;
          } else if (depth === 1 && atStart && lexeme.upper !== "IN" && lexeme.upper !== "OUT" && lexeme.upper !== "INOUT") {
            const declared = nameOf(lexeme);
            if (declared) names.add(declared);
            atStart = false;
          }
        }
      }
    }
  }

  for (let index = 0; index < lexemes.length; index++) {
    const next = lexemes[index + 1]?.upper;
    if (lexemes[index].upper !== "DECLARE") continue;
    // A handler declares nothing; what a cursor or a condition declares is no variable.
    if (next === "CONTINUE" || next === "EXIT" || next === "UNDO") continue;
    const ofOneDeclaration: string[] = [];
    let position = index + 1;
    while (position < lexemes.length) {
      const declared = nameOf(lexemes[position]);
      if (declared === null) break;
      ofOneDeclaration.push(declared);
      position++;
      if (lexemes[position]?.text !== ",") break;
      position++;
    }
    if (lexemes[position]?.upper !== "CURSOR" && lexemes[position]?.upper !== "CONDITION") {
      ofOneDeclaration.forEach((declared) => names.add(declared));
    }
  }
  return names;
}

/**
 * The name in a quoted name, with a doubled quote character standing for one; any other
 * text as it is. Under ANSI_QUOTES a name is written with double quotes.
 */
function plainName(text: string): string {
  if (text.startsWith("`")) return text.slice(1, -1).replaceAll("``", "`");
  if (text.startsWith('"')) return text.slice(1, -1).replaceAll('""', '"');
  return text;
}

/** The kind of a piece of text, by what it is and where it stands. */
function kindOf(lexemes: Lexeme[], position: number, names: Set<string>): TokenKind {
  const lexeme = lexemes[position];
  switch (lexeme.kind) {
    case "quoted":
      // A quoted name that is a parameter or a variable declared is one, as it is unquoted.
      return names.has(plainName(lexeme.text).toLowerCase()) ? "variable" : "identifier";
    case "number":
      return "number";
    case "string":
      return "string";
    case "comment":
      return "comment";
    case "user":
    case "system": {
      // `user`@`host` in a DEFINER clause reads as a variable: it is a name.
      const before = lexemes[position - 1];
      return before?.kind === "quoted" || before?.kind === "string" ? "identifier" : lexeme.kind === "user" ? "userVariable" : "systemVariable";
    }
    case "symbol":
      return "text";
  }
  const word = lexeme.upper;
  // The piece before this one, past the IF NOT EXISTS and IF EXISTS of a definition.
  let at = position - 1;
  while (lexemes[at]?.kind === "word" && (lexemes[at].upper === "IF" || lexemes[at].upper === "NOT" || lexemes[at].upper === "EXISTS")) at--;
  const before = lexemes[at];
  if (TYPES.has(word)) return "type";
  // schema.table.column: a name with a dot on either side is part of a qualified name, and a variable is never qualified.
  const qualified = before?.text === "." || lexemes[position + 1]?.text === ".";
  if (!qualified && names.has(lexeme.text.toLowerCase())) return "variable";
  if (KEYWORDS.has(word)) return "keyword";
  // NEW and OLD are the rows of a trigger.
  if ((word === "NEW" || word === "OLD") && lexemes[position + 1]?.text === ".") return "keyword";
  // A procedure that is called, and a table that is named, are no functions, though parentheses may follow.
  const isCalled = before?.kind === "word" && (before.upper === "CALL" || TABLE_WORDS.has(before.upper));
  // A name before parentheses calls a function: MySQL has no other use for one.
  if (!isCalled && lexemes[position + 1]?.text === "(") return "function";
  if (TYPES_IN_PLACE.has(word)) {
    const earlier = lexemes[position - 2];
    // After AS, as in CAST(what AS type); or after a name that is none of the language's own words and that starts an item.
    const afterAs = before?.kind === "word" && before.upper === "AS";
    const afterName = before?.kind === "quoted" || (before?.kind === "word" && !KEYWORDS.has(before.upper));
    const starts = earlier && (earlier.text === "(" || earlier.text === "," ? earlier.text : earlier.upper);
    return afterAs || (afterName && starts && BEFORE_A_NAME.has(starts)) ? "type" : "identifier";
  }
  return "identifier";
}

// ------------------------------------------------------------ what names lead to

/**
 * Finds the names that lead to an object: a procedure after CALL, or after the word
 * PROCEDURE or FUNCTION; a table or a view after FROM, JOIN, UPDATE, INTO and the like;
 * a stored function where a function is called. A name without a schema names an object
 * of the database the text belongs to. A name that names nothing, or names it with the
 * wrong kind, leads nowhere.
 */
function findRefs(
  lexemes: Lexeme[], index: ObjectIndex | null, database: string, self: Named | null,
): Map<number, ObjectRef> {
  const refs = new Map<number, ObjectRef>();
  if (!index) return refs;
  type Expect = "PROCEDURE" | "FUNCTION" | "TABLE";
  /** What the next name is, when the text says so. */
  let expect: Expect | null = null;
  /** The depth of parentheses at which a FROM list is open: after a comma in it comes another table. */
  let listDepth = -1;
  let depth = 0;

  const lead = (position: number, found: ObjectRef | null) => {
    // The definition of what is shown is where the cursor already is.
    if (found && !sameRef(found, self)) refs.set(position, found);
  };

  for (let position = 0; position < lexemes.length; position++) {
    const lexeme = lexemes[position];
    const next = lexemes[position + 1];
    if (lexeme.kind === "symbol") {
      if (lexeme.text === "(") depth++;
      else if (lexeme.text === ")") {
        depth--;
        if (depth < listDepth) listDepth = -1;
      } else if (lexeme.text === ",") {
        if (depth === listDepth && expect === null) expect = "TABLE";
      } else if (lexeme.text === ";") {
        expect = null;
        listDepth = -1;
      }
      continue;
    }
    if (lexeme.kind === "string" || lexeme.kind === "comment" || lexeme.kind === "number" || lexeme.kind === "user" || lexeme.kind === "system") continue;

    if (lexeme.kind === "word" && KEYWORDS.has(lexeme.upper)) {
      const word = lexeme.upper;
      if (word === "CALL") expect = "PROCEDURE";
      else if (word === "PROCEDURE" || word === "FUNCTION") expect = word;
      else if (TABLE_WORDS.has(word)) {
        expect = "TABLE";
        // FROM a, b: the list is open at the depth of the FROM.
        listDepth = word === "FROM" ? depth : -1;
      } else if (word === "ON" && BEFORE_ON_A_TABLE.has(lexemes[position - 1]?.upper ?? "")) expect = "TABLE";
      // CREATE TABLE IF NOT EXISTS t, DROP PROCEDURE IF EXISTS p: the name comes after these.
      else if (expect && (word === "IF" || word === "NOT" || word === "EXISTS")) continue;
      // A clause ends a FROM list; AS does not, it names an alias between two of its tables.
      else if (word !== "AS") listDepth = -1;
      continue;
    }
    if (lexeme.kind !== "word" && lexeme.kind !== "quoted") continue;
    if (lexemes[position - 1]?.text === ".") continue;

    // schema.name: the name is the second, and the schema is not a definition of its own.
    const qualified = next?.text === "." && (lexemes[position + 2]?.kind === "word" || lexemes[position + 2]?.kind === "quoted");
    const namePosition = qualified ? position + 2 : position;
    const schema = qualified ? plainName(lexeme.text) : database;
    const name = plainName(lexemes[namePosition].text);

    // A function that is called, with its schema or without.
    const called = qualified ? lexemes[position + 3]?.text === "(" : next?.text === "(";
    if (expect) {
      // What is found where a table is named is a table or a view: the index has no other kind there.
      const found = expect === "TABLE" ? index.table(schema, name) : index.routine(schema, name);
      lead(namePosition, expect === "TABLE" ? found : found?.kind === expect ? found : null);
      expect = null;
    } else if (called) {
      lead(namePosition, index.routine(schema, name));
    }
    if (qualified) position = namePosition;
  }
  return refs;
}

// ------------------------------------------------------------ lines

export interface HighlightOptions {
  /** Whether a double-quoted name is a name and not a literal. */
  ansiQuotes?: boolean;
  /** The database a name without one belongs to. */
  database?: string;
  /** What the index knows of the server, without which no name leads anywhere. */
  index?: ObjectIndex | null;
  /** The object the text is the definition of, whose own name in it leads nowhere. */
  self?: Named | null;
}

/** The text by lines, each line cut into what has a colour of its own and what leads to a definition. */
export function highlight(source: string, options: HighlightOptions = {}): Line[] {
  const lexemes = read(source, options.ansiQuotes === true);
  const names = declaredNames(lexemes);
  const refs = findRefs(lexemes, options.index ?? null, options.database ?? "", options.self ?? null);

  const lines: Line[] = [];
  let line: Line = [];
  /** Appends text of a kind, as it is cut by the ends of lines. */
  const append = (text: string, kind: TokenKind, ref?: ObjectRef, rowVar?: string) => {
    const parts = text.split("\n");
    for (let part = 0; part < parts.length; part++) {
      if (part > 0) {
        lines.push(line);
        line = [];
      }
      const piece = parts[part];
      if (piece.length === 0) continue;
      const last = line.at(-1);
      // What runs together is shown together: fewer pieces, the same colours.
      if (last && last.kind === kind && !last.ref && !ref && !last.rowVar && !rowVar) last.text += piece;
      else line.push({ kind, text: piece, ...(ref ? { ref } : {}), ...(rowVar ? { rowVar } : {}) });
    }
  };

  let cursor = 0;
  lexemes.forEach((lexeme, position) => {
    append(source.slice(cursor, lexeme.start), "text");
    const ref = refs.get(position);
    let rowVar: string | undefined;
    // Detect trigger row references: NEW.col / OLD.col (attach to both NEW/OLD and col segments).
    if ((lexeme.kind === "word" || lexeme.kind === "quoted")
      && position >= 2
      && lexemes[position - 1]?.text === "."
      && (lexemes[position - 2]?.upper === "NEW" || lexemes[position - 2]?.upper === "OLD")) {
      rowVar = `${lexemes[position - 2].upper.toLowerCase()}.${plainName(lexeme.text).toLowerCase()}`;
    } else if ((lexeme.upper === "NEW" || lexeme.upper === "OLD")
      && lexemes[position + 1]?.text === "."
      && (lexemes[position + 2]?.kind === "word" || lexemes[position + 2]?.kind === "quoted")) {
      rowVar = `${lexeme.upper.toLowerCase()}.${plainName(lexemes[position + 2].text).toLowerCase()}`;
    }
    // A procedure that is called and a table that is named are no functions, whatever follows them.
    const kind = ref && ref.kind !== "FUNCTION" ? "identifier" : kindOf(lexemes, position, names);
    append(lexeme.text, kind, ref, rowVar);
    cursor = lexeme.start + lexeme.text.length;
  });
  append(source.slice(cursor), "text");
  lines.push(line);
  return lines;
}

/**
 * What the cursor on a line is on, for going to its definition. Whitespace and
 * punctuation are stepped over, and keywords too, so that the cursor may be on the CALL
 * of a call; a name that leads nowhere ends the search.
 */
export function referenceAt(line: Line | undefined, column: number): ObjectRef | null {
  if (!line) return null;
  let start = 0;
  let position = 0;
  for (; position < line.length; position++) {
    if (column < start + line[position].text.length) break;
    start += line[position].text.length;
  }
  for (; position < line.length; position++) {
    const segment = line[position];
    if (segment.ref) return segment.ref;
    if (segment.kind !== "text" && segment.kind !== "keyword") return null;
  }
  return null;
}

/** The segment at a 0-based column on a highlighted line, if any. */
export function segmentAt(line: Line | undefined, column: number): Segment | null {
  if (!line || column < 0) return null;
  let start = 0;
  for (const segment of line) {
    const end = start + segment.text.length;
    if (column >= start && column < end) return segment;
    start = end;
  }
  return null;
}

/** The first name of a line that leads to a definition. */
export function firstReference(line: Line | undefined): ObjectRef | null {
  return line?.find((segment) => segment.ref)?.ref ?? null;
}

/** The name of the variable, parameter, trigger NEW/OLD column, or user variable a piece of text is an occurrence of, in lower case; null when the text is none. */
export function variableOf(segment: Segment | undefined | null): string | null {
  if (!segment) return null;
  if (segment.rowVar) return segment.rowVar;
  if (segment.kind === "variable") return plainName(segment.text).toLowerCase();
  if (segment.kind === "userVariable" && segment.text.length > 1) return ("@" + plainName(segment.text.slice(1))).toLowerCase();
  return null;
}

/**
 * Computes 1-based foldable line ranges (`startLine -> endLine`) for multi-line MySQL
 * compound blocks (BEGIN..END, IF..END IF, WHILE..END WHILE, REPEAT..END REPEAT,
 * LOOP..END LOOP, CASE..END [CASE]) and multi-line block comments.
 */
export function computeFoldRanges(source: string, ansiQuotes = false): Map<number, number> {
  const ranges = new Map<number, number>();
  if (!source) return ranges;

  // Precompute 0-based line start offsets for O(log N) offset -> 1-based line lookup.
  const lineStarts: number[] = [0];
  for (let i = 0; i < source.length; i++) {
    if (source.charCodeAt(i) === 10) lineStarts.push(i + 1);
  }
  const lineOf = (offset: number): number => {
    let lo = 0;
    let hi = lineStarts.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (lineStarts[mid] <= offset) lo = mid;
      else hi = mid - 1;
    }
    return lo + 1;
  };

  const lexemes = read(source, ansiQuotes);
  const stack: { kind: string; line: number }[] = [];
  const nextNonComment = (from: number): Lexeme | undefined => {
    for (let i = from; i < lexemes.length; i++) {
      if (lexemes[i].kind !== "comment") return lexemes[i];
    }
    return undefined;
  };

  for (let i = 0; i < lexemes.length; i++) {
    const lex = lexemes[i];
    if (lex.kind === "comment") {
      const startLine = lineOf(lex.start);
      const endLine = lineOf(lex.start + lex.text.length - 1);
      if (endLine > startLine && !ranges.has(startLine)) ranges.set(startLine, endLine);
      continue;
    }
    if (lex.kind !== "word") continue;

    const word = lex.upper;
    const next = nextNonComment(i + 1);

    if (word === "BEGIN") {
      // Skip BEGIN WORK / BEGIN TRANSACTION / BEGIN;
      if (next && (next.text === ";" || next.upper === "WORK" || next.upper === "TRANSACTION")) continue;
      stack.push({ kind: "BEGIN", line: lineOf(lex.start) });
      continue;
    }

    if (word === "IF") {
      // Skip IF(...) scalar function calls and IF NOT EXISTS / IF EXISTS clauses.
      if (next && (next.text === "(" || next.upper === "EXISTS" || next.upper === "NOT")) {
        if (next.text === "(" || next.upper === "EXISTS") continue;
        const afterNot = nextNonComment(i + 2);
        if (afterNot && afterNot.upper === "EXISTS") continue;
      }
      stack.push({ kind: "IF", line: lineOf(lex.start) });
      continue;
    }

    if (word === "WHILE" || word === "REPEAT" || word === "LOOP" || word === "CASE") {
      stack.push({ kind: word, line: lineOf(lex.start) });
      continue;
    }

    if (word === "END") {
      let target = "BEGIN";
      if (next && (next.upper === "IF" || next.upper === "WHILE" || next.upper === "REPEAT" || next.upper === "LOOP" || next.upper === "CASE")) {
        target = next.upper;
        // Consume the matching keyword after END so it isn't pushed as an opener.
        while (i + 1 < lexemes.length && lexemes[i + 1] !== next) i++;
        i++;
      } else if (stack.at(-1)?.kind === "CASE") {
        // Expression CASE ... END
        target = "CASE";
      }

      for (let s = stack.length - 1; s >= 0; s--) {
        if (stack[s].kind === target) {
          const opened = stack[s];
          stack.splice(s);
          const endLine = lineOf(lex.start);
          if (endLine > opened.line && !ranges.has(opened.line)) {
            ranges.set(opened.line, endLine);
          }
          break;
        }
      }
    }
  }

  return ranges;
}

export interface SqlDiagnostic {
  line: number;
  message: string;
}

/**
 * Lightweight instant MySQL/MariaDB structural syntax check for editor diagnostics:
 * checks unclosed strings/comments, unbalanced parentheses, and unclosed compound blocks.
 */
/**
 * Lightweight MySQL/MariaDB syntax & semantic diagnostics for real-time editor feedback:
 * checks unclosed strings/comments, unbalanced parentheses, unclosed compound blocks,
 * duplicate DECLARE variables, CALLs to missing procedures, and undeclared SET targets.
 */
export function checkSqlDiagnostics(
  source: string,
  ansiQuotes = false,
  knownProcedures?: ReadonlySet<string> | null,
): SqlDiagnostic[] {
  const diags: SqlDiagnostic[] = [];
  if (!source.trim()) return diags;

  const lineStarts: number[] = [0];
  for (let i = 0; i < source.length; i++) {
    if (source.charCodeAt(i) === 10) lineStarts.push(i + 1);
  }
  const lineOf = (offset: number): number => {
    let lo = 0;
    let hi = lineStarts.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (lineStarts[mid] <= offset) lo = mid;
      else hi = mid - 1;
    }
    return lo + 1;
  };

  const lexemes = read(source, ansiQuotes);
  const parenStack: number[] = [];
  const blockStack: { kind: string; line: number }[] = [];
  const nextNonComment = (from: number): Lexeme | undefined => {
    for (let i = from; i < lexemes.length; i++) {
      if (lexemes[i].kind !== "comment") return lexemes[i];
    }
    return undefined;
  };

  for (let i = 0; i < lexemes.length; i++) {
    const lex = lexemes[i];
    if (lex.kind === "comment") {
      if (lex.text.startsWith("/*") && !lex.text.endsWith("*/")) {
        diags.push({ line: lineOf(lex.start), message: "Unclosed block comment /* ... */" });
      }
      continue;
    }
    if (lex.kind === "string") {
      const q = lex.text[0];
      if (lex.text.length < 2 || lex.text[lex.text.length - 1] !== q) {
        diags.push({ line: lineOf(lex.start), message: `Unclosed string literal (${q})` });
      }
      continue;
    }
    if (lex.kind === "symbol") {
      if (lex.text === "(") parenStack.push(lineOf(lex.start));
      else if (lex.text === ")") {
        if (parenStack.length === 0) diags.push({ line: lineOf(lex.start), message: "Unexpected closing parenthesis ')'" });
        else parenStack.pop();
      }
      continue;
    }
    if (lex.kind !== "word") continue;

    const word = lex.upper;
    const next = nextNonComment(i + 1);

    if (word === "BEGIN") {
      if (next && (next.text === ";" || next.upper === "WORK" || next.upper === "TRANSACTION")) continue;
      blockStack.push({ kind: "BEGIN", line: lineOf(lex.start) });
    } else if (word === "IF") {
      if (next && (next.text === "(" || next.upper === "EXISTS" || next.upper === "NOT")) continue;
      blockStack.push({ kind: "IF", line: lineOf(lex.start) });
      // Verify a matching THEN exists before the next semicolon or END.
      let foundThen = false;
      let pDepth = 0;
      for (let k = i + 1; k < lexemes.length; k++) {
        const lk = lexemes[k];
        if (lk.kind === "comment") continue;
        if (lk.kind === "symbol" && lk.text === "(") pDepth++;
        else if (lk.kind === "symbol" && lk.text === ")" && pDepth > 0) pDepth--;
        else if (pDepth === 0 && lk.kind === "word" && lk.upper === "THEN") { foundThen = true; break; }
        else if (pDepth === 0 && ((lk.kind === "symbol" && lk.text === ";") || (lk.kind === "word" && lk.upper === "END"))) break;
      }
      if (!foundThen) {
        diags.push({ line: lineOf(lex.start), message: "IF statement appears to be missing THEN" });
      }
    } else if (word === "WHILE") {
      blockStack.push({ kind: word, line: lineOf(lex.start) });
      let foundDo = false;
      let pDepth = 0;
      for (let k = i + 1; k < lexemes.length; k++) {
        const lk = lexemes[k];
        if (lk.kind === "comment") continue;
        if (lk.kind === "symbol" && lk.text === "(") pDepth++;
        else if (lk.kind === "symbol" && lk.text === ")" && pDepth > 0) pDepth--;
        else if (pDepth === 0 && lk.kind === "word" && (lk.upper === "DO" || lk.upper === "LOOP")) { foundDo = true; break; }
        else if (pDepth === 0 && ((lk.kind === "symbol" && lk.text === ";") || (lk.kind === "word" && lk.upper === "END"))) break;
      }
      if (!foundDo) {
        diags.push({ line: lineOf(lex.start), message: "WHILE statement appears to be missing DO" });
      }
    } else if (word === "REPEAT" || word === "LOOP" || word === "CASE") {
      blockStack.push({ kind: word, line: lineOf(lex.start) });
    } else if (word === "FOR") {
      // Skip FOR EACH ROW / FOR UPDATE / FOR SHARE / FOR NOT FOUND / CURSOR FOR
      const prev = i > 0 ? lexemes[i - 1] : undefined;
      if (prev && (prev.upper === "HANDLER" || prev.upper === "CURSOR" || prev.upper === "CONDITION")) continue;
      if (next && (next.upper === "EACH" || next.upper === "UPDATE" || next.upper === "SHARE" || next.upper === "SYSTEM_TIME")) continue;
      // Only treat `FOR var IN ...` as a MariaDB FOR block
      if (next && (next.kind === "word" || next.kind === "quoted") && nextNonComment(i + 2)?.upper === "IN") {
        blockStack.push({ kind: "FOR", line: lineOf(lex.start) });
      }
    } else if (word === "END") {
      let target = "BEGIN";
      if (next && (next.upper === "IF" || next.upper === "WHILE" || next.upper === "REPEAT" || next.upper === "LOOP" || next.upper === "CASE" || next.upper === "FOR")) {
        target = next.upper;
        while (i + 1 < lexemes.length && lexemes[i + 1] !== next) i++;
        i++;
      } else if (blockStack.at(-1)?.kind === "CASE") {
        target = "CASE";
      }
      const matchIdx = (() => {
        for (let s = blockStack.length - 1; s >= 0; s--) {
          if (blockStack[s].kind === target) return s;
        }
        return -1;
      })();
      if (matchIdx < 0) {
        diags.push({ line: lineOf(lex.start), message: `Unexpected END${target === "BEGIN" ? "" : ` ${target}`} without matching ${target}` });
      } else {
        blockStack.splice(matchIdx, 1);
      }
    }
  }

  for (const line of parenStack) {
    diags.push({ line, message: "Unclosed parenthesis '('" });
  }
  for (const blk of blockStack) {
    diags.push({ line: blk.line, message: `Unclosed ${blk.kind} block (missing END${blk.kind === "BEGIN" ? "" : ` ${blk.kind}`})` });
  }

  // Semantic checks: duplicate DECLARE variables, missing CALL targets, undeclared SET targets in routine bodies.
  const declaredSet = declaredNames(lexemes);
  const seenDeclares = new Set<string>();
  const isRoutineSource = /\bCREATE\b[\s\S]{0,160}\b(?:PROCEDURE|FUNCTION|TRIGGER|EVENT)\b/i.test(source);
  const setNonVarKeywords = new Set([
    "SESSION", "GLOBAL", "LOCAL", "PERSIST", "PERSIST_ONLY", "NAMES", "CHARACTER", "CHARSET",
    "TRANSACTION", "PASSWORD", "DEFAULT", "RESOURCE", "ROLE", "AUTOCOMMIT", "SQL_MODE",
    "SQL_SAFE_UPDATES", "FOREIGN_KEY_CHECKS", "UNIQUE_CHECKS", "TIME_ZONE", "GROUP_CONCAT_MAX_LEN",
    "NEW", "OLD",
  ]);

  let inRoutineBody = false;
  let stmtHead = "";
  for (let i = 0; i < lexemes.length; i++) {
    const lex = lexemes[i];
    if (lex.kind === "comment") continue;
    if (lex.kind === "symbol" && lex.text === ";") {
      stmtHead = "";
      continue;
    }
    if (!stmtHead && lex.kind === "word") {
      stmtHead = lex.upper;
      if (lex.upper === "BEGIN") inRoutineBody = true;
    }

    // 1. Duplicate DECLARE local variable name
    if (lex.kind === "word" && lex.upper === "DECLARE") {
      const next1 = nextNonComment(i + 1);
      if (next1 && (next1.kind === "word" || next1.kind === "quoted")) {
        const u1 = next1.upper;
        if (u1 !== "CONTINUE" && u1 !== "EXIT" && u1 !== "UNDO" && u1 !== "HANDLER") {
          const next2 = nextNonComment(i + 2);
          if (next2 && next2.upper !== "CONDITION" && next2.upper !== "CURSOR") {
            const vName = plainName(next1.text).toLowerCase();
            if (seenDeclares.has(vName)) {
              diags.push({ line: lineOf(next1.start), message: `Duplicate DECLARE variable \`${plainName(next1.text)}\`` });
            } else {
              seenDeclares.add(vName);
            }
          }
        }
      }
    }

    // 2. CALL to missing procedure (when schema catalog is loaded and call is unqualified)
    if (knownProcedures && knownProcedures.size > 0 && lex.kind === "word" && lex.upper === "CALL") {
      const next1 = nextNonComment(i + 1);
      const next2 = next1 ? nextNonComment(i + 2) : undefined;
      if (next1 && (next1.kind === "word" || next1.kind === "quoted") && next2?.text !== ".") {
        const procName = plainName(next1.text).toLowerCase();
        if (!knownProcedures.has(procName)) {
          diags.push({ line: lineOf(next1.start), message: `Procedure \`${plainName(next1.text)}\` not found in current schema` });
        }
      }
    }

    // 3. Undeclared local variable target in `SET var = ...` inside a routine body (ignoring UPDATE ... SET)
    if (isRoutineSource && inRoutineBody && stmtHead === "SET" && lex.kind === "word" && lex.upper === "SET") {
      const target = nextNonComment(i + 1);
      const after = target ? nextNonComment(i + 2) : undefined;
      if (target
        && (target.kind === "word" || target.kind === "quoted")
        && after?.kind === "symbol" && (after.text === "=" || after.text === ":=")) {
        const upper = target.upper;
        const lower = plainName(target.text).toLowerCase();
        if (!setNonVarKeywords.has(upper) && !declaredSet.has(lower)) {
          diags.push({ line: lineOf(target.start), message: `Undeclared variable \`${plainName(target.text)}\` in SET` });
        }
      }
    }
  }

  return diags;
}

/**
 * Finds all editable character ranges `{ from, to }` for the local variable or parameter
 * at `offset` within `source`, excluding strings, comments, member accesses (`t.col`),
 * and function calls (`fn(`). Returns null if the cursor is not on a declared local symbol.
 */
export function findLocalRenameRanges(
  source: string,
  offset: number,
  ansiQuotes = false,
): { name: string; ranges: { from: number; to: number }[] } | null {
  const lexemes = read(source, ansiQuotes);
  const declared = declaredNames(lexemes);
  let targetLex: Lexeme | null = null;
  for (const lex of lexemes) {
    if (offset >= lex.start && offset <= lex.start + lex.text.length) {
      if (lex.kind === "word" || lex.kind === "quoted") targetLex = lex;
      break;
    }
  }
  if (!targetLex) return null;
  const targetName = plainName(targetLex.text);
  const targetLower = targetName.toLowerCase();
  if (!declared.has(targetLower)) return null;

  const ranges: { from: number; to: number }[] = [];
  for (let i = 0; i < lexemes.length; i++) {
    const lex = lexemes[i];
    if (lex.kind !== "word" && lex.kind !== "quoted") continue;
    if (plainName(lex.text).toLowerCase() !== targetLower) continue;
    const prev = i > 0 ? lexemes[i - 1] : null;
    const next = i + 1 < lexemes.length ? lexemes[i + 1] : null;
    if (prev?.kind === "symbol" && prev.text === ".") continue;
    if (next?.kind === "symbol" && (next.text === "." || next.text === "(")) continue;
    if (lex.kind === "quoted" && lex.text.length >= 2) {
      ranges.push({ from: lex.start + 1, to: lex.start + lex.text.length - 1 });
    } else {
      ranges.push({ from: lex.start, to: lex.start + lex.text.length });
    }
  }
  return ranges.length > 0 ? { name: targetName, ranges } : null;
}

/**
 * Splits overly long single-line SQL queries on top-level major clauses (FROM, JOIN, WHERE,
 * GROUP BY, HAVING, ORDER BY, LIMIT, UNION) while keeping parentheses, strings, and comments intact.
 */
function expandLongQueryLine(line: string, ansiQuotes: boolean): string[] {
  if (line.length < 72 || !/^(?:SELECT|UPDATE|DELETE|INSERT|REPLACE|WITH)\b/i.test(line)) {
    return [line];
  }
  const lexemes = read(line, ansiQuotes);
  const breakPositions: number[] = [];
  let depth = 0;

  for (let i = 1; i < lexemes.length; i++) {
    const lex = lexemes[i];
    if (lex.kind === "symbol") {
      if (lex.text === "(") depth++;
      else if (lex.text === ")" && depth > 0) depth--;
      continue;
    }
    if (depth > 0 || lex.kind !== "word") continue;

    const u = lex.upper;
    const prev = lexemes[i - 1];
    const next = lexemes[i + 1];

    if (u === "FROM" || u === "WHERE" || u === "HAVING" || u === "LIMIT" || u === "UNION" || u === "SET") {
      breakPositions.push(lex.start);
    } else if ((u === "GROUP" || u === "ORDER") && next?.kind === "word" && next.upper === "BY") {
      breakPositions.push(lex.start);
    } else if ((u === "LEFT" || u === "RIGHT" || u === "INNER" || u === "CROSS" || u === "STRAIGHT_JOIN")
      && (u === "STRAIGHT_JOIN" || (next?.kind === "word" && (next.upper === "JOIN" || next.upper === "OUTER")))) {
      breakPositions.push(lex.start);
    } else if (u === "JOIN" && !(prev?.kind === "word" && (prev.upper === "LEFT" || prev.upper === "RIGHT" || prev.upper === "INNER" || prev.upper === "OUTER" || prev.upper === "CROSS"))) {
      breakPositions.push(lex.start);
    }
  }

  if (breakPositions.length === 0) return [line];
  const parts: string[] = [];
  let start = 0;
  for (const pos of breakPositions) {
    const piece = line.slice(start, pos).trim();
    if (piece) parts.push(piece);
    start = pos;
  }
  const tail = line.slice(start).trim();
  if (tail) parts.push(tail);
  return parts;
}

/**
 * Clean MySQL/MariaDB SQL formatter that normalizes indentation for compound blocks
 * (BEGIN/END, IF/ELSEIF/ELSE/END IF, WHILE/LOOP/REPEAT/FOR, CASE/WHEN), wraps long
 * single-line queries onto major clauses, and uppercases reserved keywords while
 * preserving strings, quoted identifiers, and comments verbatim.
 */
export function formatMySql(source: string, ansiQuotes = false): string {
  const normalized = source.replace(/\r\n/g, "\n").trim();
  if (!normalized) return source;

  const expandedLines: string[] = [];
  for (const rawLine of normalized.split("\n")) {
    const trimmed = rawLine.trim();
    if (!trimmed) {
      expandedLines.push("");
      continue;
    }
    const isComment = trimmed.startsWith("--") || trimmed.startsWith("#") || trimmed.startsWith("/*");
    if (isComment) {
      expandedLines.push(trimmed);
    } else {
      expandedLines.push(...expandLongQueryLine(trimmed, ansiQuotes));
    }
  }

  const out: string[] = [];
  let indent = 0;

  const dedentBefore = /^\s*(?:END\b|ELSE\b|ELSEIF\b|ELSIF\b|UNTIL\b|WHEN\b|EXCEPTION\b)/i;
  const dedentOnly = /^\s*(?:ELSE\b|ELSEIF\b|ELSIF\b|WHEN\b|EXCEPTION\b)/i;
  const opensBlock = /\b(?:BEGIN|THEN|DO|LOOP|REPEAT|CASE)\s*(?:--.*|#.*)?$/i;
  const closesOnSameLine = /\bEND(?:\s+(?:IF|WHILE|REPEAT|LOOP|CASE|FOR))?\b/i;

  for (const trimmed of expandedLines) {
    if (!trimmed) {
      if (out.length > 0 && out[out.length - 1] !== "") out.push("");
      continue;
    }

    const isComment = trimmed.startsWith("--") || trimmed.startsWith("#") || trimmed.startsWith("/*");
    let lineIndent = indent;
    if (!isComment && dedentBefore.test(trimmed)) {
      lineIndent = Math.max(0, indent - 1);
      if (!dedentOnly.test(trimmed)) {
        indent = lineIndent;
      }
    }

    // Uppercase unquoted SQL keywords on this line while keeping strings/comments/quoted idents intact.
    const lexemes = read(trimmed, ansiQuotes);
    let formatted = "";
    let cursor = 0;
    for (const lex of lexemes) {
      formatted += trimmed.slice(cursor, lex.start);
      if (lex.kind === "word" && (KEYWORDS.has(lex.upper) || TYPES.has(lex.upper))) {
        formatted += lex.upper;
      } else {
        formatted += lex.text;
      }
      cursor = lex.start + lex.text.length;
    }
    formatted += trimmed.slice(cursor);

    out.push("  ".repeat(lineIndent) + formatted);

    if (!isComment) {
      const isBeginTxn = /^\s*BEGIN\s*(?:WORK|TRANSACTION|;|$)/i.test(trimmed) && !/^\s*BEGIN\s*(?:--.*|#.*)?$/i.test(trimmed);
      if (!isBeginTxn && opensBlock.test(trimmed) && !closesOnSameLine.test(trimmed)) {
        indent = lineIndent + 1;
      } else if (dedentOnly.test(trimmed) && !closesOnSameLine.test(trimmed)) {
        indent = lineIndent + 1;
      }
    }
  }

  return out.join("\n") + "\n";
}
