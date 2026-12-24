// A4a — whether ArtifactCard offers "Generate test cases" for an
// artifact. A rejected artifact is not built on; this only hides the button, the API refuses the
// request itself (GenerationInputs in AiReap.Application, HTTP 409).
import { isInactiveStatus } from '../api/types.ts';

// Rejected or retired requirements are never generated from (GenerationInputs on the server refuses them too).
export function canGenerateDownstream(status: number): boolean {
  return !isInactiveStatus(status);
}
