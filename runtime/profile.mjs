/* Permission-profile helper: decides which engine permission requests are safe read-only access to the project's own source. */
import { realpathSync } from "node:fs";
import { relative, isAbsolute } from "node:path";

// Engine-neutral: `request` is a normalized permission request (see engine\contract.mjs); `managed` means the engine
// flagged it as needing a human regardless of any allow-all setting.
/**
 * True only for a non-managed "read" of an absolute path that resolves (via realpath) to an allow-listed project source file
 * under `root` (top-level *.cs, MyDot.csproj, package(-lock).json, SOURCE-PROMPT.md, ThirdPartyNotices.txt, runtime|tests *.mjs/*.ps1).
 * Returns false on any resolution error.
 * @param {{kind: string, managed?: boolean, path?: string, resolvedPath?: string}} request Normalized permission request.
 * @param {string} root Project root directory.
 * @returns {boolean}
 */
export function isProjectSourceRead(request, root) {
  const requestedPath = request.resolvedPath ?? request.path;
  if (request.kind !== "read" || request.managed ||
      typeof requestedPath !== "string" || !isAbsolute(requestedPath)) return false;
  try {
    const path = relative(realpathSync(root), realpathSync(requestedPath));
    return /^(?:[^\\/]+\.cs|MyDot\.csproj|package(?:-lock)?\.json|SOURCE-PROMPT\.md|ThirdPartyNotices\.txt|(?:runtime|tests)[\\/][^\\/]+\.(?:mjs|ps1))$/i.test(path);
  } catch { return false; }
}
