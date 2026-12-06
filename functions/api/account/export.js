// Authenticated per-user account deck export route (bounded streaming JSON).

import { handleLivePrivateStorageRequest, methodNotAllowedResponse } from "../../_lib/account-runtime.js";

export async function onRequestGet(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequest() {
  return methodNotAllowedResponse(["GET"]);
}
