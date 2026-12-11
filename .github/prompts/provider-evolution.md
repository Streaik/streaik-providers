We are working on Streaik, a greenfield AI platform. We support a wide range of providers, including many niche providers.

Find and deeply analyze existing provider implementations, compare them with their official API documentation, and identify things that we should update.

Only rely on information that can be officially verified through the provider's API documentation. Keep searching until you find a provider with an available update or a missing capability.

Make sure you adhere to our existing contracts. Do not change the contracts and keep everything within them. Also make sure we support raw provider metadata passthrough wherever possible.

Immediately implement the update and create a PR. Check existing PRs and recent commits to avoid duplicate work. If changes are needed in other repositories, mention them in the PR.

Do not update the README unless an update to the provider support matrix is needed.

Please prioritize niche providers and do not limit your research to provider metadata. Also investigate provider capabilities that may not be covered yet, such as image generation, embeddings, decision API support, and other officially documented capabilities.