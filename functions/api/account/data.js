// Authenticated per-user account data deletion route (requires explicit confirmation).

import { handleLivePrivateStorageRequest, methodNotAllowedResponse } from "../../_lib/account-runtime.js";

export async function onRequestDelete(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequest() {
  return methodNotAllowedResponse(["DELETE"]);
}
