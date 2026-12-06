---
title: API reference
sidebar_position: 7
description: Where to find the machine-readable OpenAPI description of the ReelBolt API.
---

# API reference

The full list of routes, parameters and answers is published as an OpenAPI 3 document on your ReelBolt
address:

```text
https://<your ReelBolt address>/api/public/v1/openapi.json
```

It needs no key. Import it into a tool such as Postman or Insomnia, or use it to generate a client in your
language. It is available when the API is turned on for your installation.

Every operation is also written out in the [generated reference](./reference/operations.md): one page per
resource, with the method, path, scopes, parameters, request and response fields, an example and the error
codes. The pages are built from the same description, so they always match it. The same operation names are
the commands of the `reelbolt` tool.

For how to use it, start with the [quick start](./index.md), try the [ten common tasks](./common-tasks.md), then read [Keys](./keys.md) and
[Errors](./errors.md).
