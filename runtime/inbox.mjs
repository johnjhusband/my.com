/* Pasted-attachment handling: validates inbox files, describes them for the model and builds native image inputs. */
import { existsSync, statSync, realpathSync, readFileSync, openSync, readSync, closeSync } from "node:fs";
import { join, relative, isAbsolute, basename, extname } from "node:path";

/** Attachment limits in bytes (and count per message); nativeImage is the largest image sent as a native model input. */
export const INBOX_LIMITS = {
  count: 10,
  image: 10 * 1024 * 1024,
  file: 50 * 1024 * 1024,
  other: 10 * 1024 * 1024,
  nativeImage: 5 * 1024 * 1024,
  total: 100 * 1024 * 1024
};
const imageTypes = { ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".gif": "image/gif", ".webp": "image/webp", ".bmp": "image/bmp" };
const nativeImageTypes = new Set(["image/png", "image/jpeg", "image/gif", "image/webp"]);
const textExtensions = new Set([".txt", ".md", ".csv", ".json", ".xml", ".html", ".htm", ".log", ".yml", ".yaml", ".ini", ".cs", ".mjs", ".js", ".ts", ".py", ".ps1", ".sql", ".rtf", ".tsv"]);

/** @param {string} root myDot root. @returns {string} The data\inbox folder. */
export const inboxRoot = root => join(root, "data", "inbox");

const fmt = bytes => bytes >= 1048576 ? `${(bytes / 1048576).toFixed(1)} MB` : bytes >= 1024 ? `${(bytes / 1024).toFixed(1)} KB` : `${bytes} B`;

// Identifies an image by its leading bytes, regardless of the file's name.
/** @param {string} path File to inspect. @returns {string|undefined} MIME for PNG/JPEG/GIF/WebP/BMP, else undefined (also on read errors). */
export function sniffImageMime(path) {
  try {
    const fd = openSync(path, "r");
    const b = Buffer.alloc(32);
    let n;
    try { n = readSync(fd, b, 0, 32, 0); } finally { closeSync(fd); }
    if (n >= 8 && b.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))) return "image/png";
    if (n >= 3 && b[0] === 0xff && b[1] === 0xd8 && b[2] === 0xff) return "image/jpeg";
    if (n >= 6 && /^GIF8[79]a$/.test(b.toString("latin1", 0, 6))) return "image/gif";
    if (n >= 12 && b.toString("latin1", 0, 4) === "RIFF" && b.toString("latin1", 8, 12) === "WEBP") return "image/webp";
    if (n >= 18 && b[0] === 0x42 && b[1] === 0x4d && [12, 40, 52, 56, 108, 124].includes(b.readUInt32LE(14))) return "image/bmp";
  } catch { /* fall back to the extension */ }
  return undefined;
}

/** True when the real path of `path` is strictly inside the inbox folder. */
function insideInbox(root, path) {
  try {
    const base = realpathSync(inboxRoot(root));
    const rel = relative(base, realpathSync(path));
    return rel !== "" && !rel.startsWith("..") && !isAbsolute(rel);
  } catch { return false; }
}

/**
 * @typedef {{path: string, name: string, kind: "image"|"file"|"other"|"folder-reference", mime: string, size: number, description: string}} Attachment
 */
// Validates attachment metadata from the UI against the real files; never trusts sizes or paths it was given.
/**
 * Accepts inbox files (or folder references) within count, per-kind and total size limits.
 * @param {string} root myDot root.
 * @param {Array<{path: string, kind?: string, reference?: boolean, description?: string}>} [list]
 * @returns {Attachment[]}
 * @throws {Error} When the list is invalid, too large, missing on disk or outside the inbox.
 */
export function validateAttachments(root, list = []) {
  if (!Array.isArray(list)) throw new Error("Attachments must be a list.");
  if (list.length > INBOX_LIMITS.count) throw new Error(`Too many attachments: at most ${INBOX_LIMITS.count} per message.`);
  let total = 0;
  const result = list.map(item => {
    const path = item?.path;
    if (typeof path !== "string" || !isAbsolute(path) || !existsSync(path)) throw new Error(`Attachment is missing on disk: ${path ?? "(no path)"}`);
    const info = statSync(path);
    const name = basename(path);
    if (item.reference === true) {
      if (!info.isDirectory()) throw new Error(`Attachment reference ${name} is not a folder.`);
      return { path, name, kind: "folder-reference", mime: "inode/directory", size: 0, description: "Folder pasted by reference (not copied)." };
    }
    if (!info.isFile() || !insideInbox(root, path)) throw new Error(`Attachment ${name} is not a file in the myDot inbox.`);
    const mime = sniffImageMime(path) ?? imageTypes[extname(name).toLowerCase()];
    const kind = mime ? "image" : item.kind === "other" ? "other" : "file";
    const limit = INBOX_LIMITS[kind === "image" ? "image" : kind === "other" ? "other" : "file"];
    if (info.size > limit) throw new Error(`Attachment ${name} is ${fmt(info.size)}; the ${kind} limit is ${fmt(limit)}.`);
    total += info.size;
    if (total > INBOX_LIMITS.total) throw new Error(`Attachments total more than ${fmt(INBOX_LIMITS.total)}.`);
    const text = textExtensions.has(extname(name).toLowerCase());
    return {
      path, name, kind, size: info.size, mime: mime ?? (text ? "text/plain" : "application/octet-stream"),
      description: typeof item.description === "string" ? item.description.slice(0, 300) : ""
    };
  });
  return result;
}

/** @param {Attachment[]} list @returns {string} Text block listing each attachment with path and how to access it; "" when empty. */
export function describeAttachments(list) {
  if (!list.length) return "";
  const lines = list.map((a, i) => {
    const how = a.kind === "image" && a.size <= INBOX_LIMITS.nativeImage && nativeImageTypes.has(a.mime)
      ? "also attached as a native image input"
      : a.mime === "text/plain" ? "text: read it with read_file" : a.kind === "folder-reference" ? "folder: list_directory, or give the path to a worker" : "stored by path only: give the path to a worker";
    return `${i + 1}. ${a.name} | ${a.kind} | ${a.mime} | ${a.kind === "folder-reference" ? "folder" : fmt(a.size)} | ${a.path} | ${how}${a.description ? ` | ${a.description}` : ""}`;
  });
  return `\n\n[Pasted attachments saved by myDot; absolute paths below are readable by you (read_file) and by workers]\n${lines.join("\n")}`;
}

/** @param {Attachment[]} list @returns {Array<{type: "blob", data: string, mimeType: string, displayName: string}>} Base64 inputs for images small enough and of a supported type. */
export function nativeAttachments(list) {
  return list.filter(a => a.kind === "image" && a.size <= INBOX_LIMITS.nativeImage && nativeImageTypes.has(a.mime))
    .map(a => ({ type: "blob", data: readFileSync(a.path).toString("base64"), mimeType: a.mime, displayName: a.name }));
}

// Lets workers read inbox files without a prompt; only the data\inbox tree qualifies.
/** @param {{kind: string, managed?: boolean, path?: string, resolvedPath?: string}} request Normalized permission request. @param {string} root myDot root. @returns {boolean} */
export function isInboxRead(request, root) {
  const requestedPath = request.resolvedPath ?? request.path;
  if (request.kind !== "read" || request.managed ||
      typeof requestedPath !== "string" || !isAbsolute(requestedPath)) return false;
  return insideInbox(root, requestedPath);
}
