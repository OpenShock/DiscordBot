import { defineEnvVars } from '@sveltejs/kit/env';

export const variables = defineEnvVars({
  PUBLIC_DISCORD_CLIENT_ID: { public: true, static: true },
  PUBLIC_API_BASE: { public: true, static: true },
});
