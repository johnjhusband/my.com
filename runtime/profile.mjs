import { realpathSync } from "node:fs";
import { relative, isAbsolute } from "node:path";

// Engine-neutral: `request` is a normalized permission request (see engine\contract.mjs); `managed` means the engine
// flagged it as needing a human regardless of any allow-all setting.
export function isProjectSourceRead(request, root) {
  const requestedPath = request.resolvedPath ?? request.path;
  if (request.kind !== "read" || request.managed ||
      typeof requestedPath !== "string" || !isAbsolute(requestedPath)) return false;
  try {
    const path = relative(realpathSync(root), realpathSync(requestedPath));
    return /^(?:[^\\/]+\.cs|MyDot\.csproj|package(?:-lock)?\.json|SOURCE-PROMPT\.md|ThirdPartyNotices\.txt|(?:runtime|tests)[\\/][^\\/]+\.(?:mjs|ps1))$/i.test(path);
  } catch { return false; }
}
