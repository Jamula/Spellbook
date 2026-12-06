// Authenticated per-user deck item route: GET, PUT (If-Match CAS), and DELETE (If-Match CAS).

import { handleLivePrivateStorageRequest, methodNotAllowedResponse } from "../../_lib/account-runtime.js";

export async function onRequestGet(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequestPut(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequestDelete(context) {
  return handleLivePrivateStorageRequest(context);
}

export async function onRequest() {
  return methodNotAllowedResponse(["GET", "PUT", "DELETE"]);
}
