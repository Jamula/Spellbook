// Public non-secret Auth0 / private storage availability endpoint.
// Fails closed ({ enabled: false }) when Auth0 env vars are incomplete or invalid.

import { authJsonResponse } from "../../_lib/auth-boundary.js";
import { getPublicAuthConfig, methodNotAllowedResponse } from "../../_lib/account-runtime.js";

export async function onRequestGet({ env }) {
  return authJsonResponse(getPublicAuthConfig(env), 200);
}

export async function onRequest() {
  return methodNotAllowedResponse(["GET"]);
}
