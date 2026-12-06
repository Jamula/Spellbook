// Authenticated per-user deck collection route: GET (list) and POST (create with idempotency).

import { handleLivePrivateStorageRequest, methodNotAllowedResponse } from "../../_lib/account-runtime.js";

export async function onRequestGet(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequestPost(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequest() {
  return methodNotAllowedResponse(["GET", "POST"]);
}
