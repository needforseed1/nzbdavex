---
name: deploy-unraid
description: Build or transfer this checkout's image and deploy it to Unraid when the user requests deployment.
---

# Deploy nzbdavex to Unraid

Follow the [Unraid deployment workflow](../../../docs/unraid-deployment.md) for authorization, host checks, image handling, service boundaries, and completion criteria. Creating or editing this skill does not authorize deployment.

Execute directly or delegate using the current environment's available tools. In Pi, the optional [unraid-deployer agent](../../agents/unraid-deployer.md) supplies local model and tool defaults; those defaults are not prerequisites for deployment in other environments.

When delegating, pass the authorized scope and existing validation evidence, then review the executor's result against the workflow's completion criteria. If an executor is unavailable, continue through a permitted executor under the same authorization and runtime approval requirements described in the workflow.
