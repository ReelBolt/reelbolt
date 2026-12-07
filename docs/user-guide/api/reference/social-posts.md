---
title: "Social posts"
sidebar_position: 17
description: "Every social posts operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Social posts

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## socialPosts.list

`GET /api/public/v1/social-posts`

Scopes: `social.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `status` | query | string | no |  |
| `projectId` | query | string (uuid) | no |  |
| `accountId` | query | string (uuid) | no |  |
| `take` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/social-posts" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `posts` | array of PublicSocialPostView | nullable |
| `posts[].accountId` | string | nullable |
| `posts[].failure` | string | nullable |
| `posts[].hashtags` | array of string | nullable |
| `posts[].id` | string | nullable |
| `posts[].link` | string | nullable |
| `posts[].platform` | string | nullable |
| `posts[].projectId` | string | nullable |
| `posts[].publishedAt` | string (date-time) | nullable |
| `posts[].scheduledAt` | string (date-time) | nullable |
| `posts[].scheduledLocal` | string | nullable |
| `posts[].status` | string | nullable |
| `posts[].text` | string | nullable |
| `posts[].timeZone` | string | nullable |
| `posts[].title` | string | nullable |
| `total` | integer (int32) |  |

```json
{
  "total": 1,
  "posts": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "accountId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "status": "ok",
      "platform": "example",
      "title": "Example",
      "text": "example",
      "hashtags": [
        "example"
      ],
      "scheduledLocal": "example",
      "timeZone": "example",
      "scheduledAt": "2026-12-06T10:00:00Z",
      "publishedAt": "2026-12-06T10:00:00Z",
      "link": "https://example.com/file",
      "failure": "example"
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## socialPosts.performance

`GET /api/public/v1/social-posts/performance`

Scopes: `social.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `days` | query | integer (int32) | no |  |
| `postId` | query | string (uuid) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/social-posts/performance" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `days` | integer (int32) | nullable |
| `platforms` | array of PublicPlatformMetricsView | nullable |
| `platforms[].platform` | string | nullable |
| `platforms[].posts` | integer (int32) |  |
| `platforms[].totals` | PublicMetricTotalsView |  |
| `platforms[].totals.comments` | integer (int64) | nullable |
| `platforms[].totals.likes` | integer (int64) | nullable |
| `platforms[].totals.saves` | integer (int64) | nullable |
| `platforms[].totals.shares` | integer (int64) | nullable |
| `platforms[].totals.views` | integer (int64) | nullable |
| `post` | PublicPostReadingsView |  |
| `post.latest` | PublicMetricReadingView |  |
| `post.latest.capturedAt` | string (date-time) |  |
| `post.latest.comments` | integer (int64) | nullable |
| `post.latest.likes` | integer (int64) | nullable |
| `post.latest.saves` | integer (int64) | nullable |
| `post.latest.shares` | integer (int64) | nullable |
| `post.latest.source` | string | nullable |
| `post.latest.views` | integer (int64) | nullable |
| `post.nextReadingAt` | string (date-time) | nullable |
| `post.platform` | string | nullable |
| `post.postId` | string | nullable |
| `post.readings` | array of PublicMetricReadingView | nullable |
| `post.readings[].capturedAt` | string (date-time) |  |
| `post.readings[].comments` | integer (int64) | nullable |
| `post.readings[].likes` | integer (int64) | nullable |
| `post.readings[].saves` | integer (int64) | nullable |
| `post.readings[].shares` | integer (int64) | nullable |
| `post.readings[].source` | string | nullable |
| `post.readings[].views` | integer (int64) | nullable |
| `post.status` | string | nullable |
| `posts` | array of PublicPublishedPostMetricsView | nullable |
| `posts[].latest` | PublicMetricReadingView |  |
| `posts[].latest.capturedAt` | string (date-time) |  |
| `posts[].latest.comments` | integer (int64) | nullable |
| `posts[].latest.likes` | integer (int64) | nullable |
| `posts[].latest.saves` | integer (int64) | nullable |
| `posts[].latest.shares` | integer (int64) | nullable |
| `posts[].latest.source` | string | nullable |
| `posts[].latest.views` | integer (int64) | nullable |
| `posts[].link` | string | nullable |
| `posts[].platform` | string | nullable |
| `posts[].postId` | string | nullable |
| `posts[].projectId` | string | nullable |
| `posts[].publishedAt` | string (date-time) | nullable |
| `posts[].title` | string | nullable |
| `publishedPosts` | integer (int32) | nullable |
| `totals` | PublicMetricTotalsView |  |
| `totals.comments` | integer (int64) | nullable |
| `totals.likes` | integer (int64) | nullable |
| `totals.saves` | integer (int64) | nullable |
| `totals.shares` | integer (int64) | nullable |
| `totals.views` | integer (int64) | nullable |

```json
{
  "days": 1,
  "publishedPosts": 1,
  "totals": {
    "views": 1,
    "likes": 1,
    "comments": 1,
    "shares": 1,
    "saves": 1
  },
  "platforms": [
    {
      "platform": "example",
      "posts": 1,
      "totals": {
        "views": 1,
        "likes": 1,
        "comments": 1,
        "shares": 1,
        "saves": 1
      }
    }
  ],
  "posts": [
    {
      "postId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "platform": "example",
      "title": "Example",
      "publishedAt": "2026-12-06T10:00:00Z",
      "link": "https://example.com/file",
      "latest": {
        "capturedAt": "2026-12-06T10:00:00Z",
        "views": 1,
        "likes": 1,
        "comments": 1,
        "shares": 1,
        "saves": 1,
        "source": "example"
      }
    }
  ],
  "post": {
    "postId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "platform": "example",
    "status": "ok",
    "readings": [
      {
        "capturedAt": "2026-12-06T10:00:00Z",
        "views": 1,
        "likes": 1,
        "comments": 1,
        "shares": 1,
        "saves": 1,
        "source": "example"
      }
    ],
    "latest": {
      "capturedAt": "2026-12-06T10:00:00Z",
      "views": 1,
      "likes": 1,
      "comments": 1,
      "shares": 1,
      "saves": 1,
      "source": "example"
    },
    "nextReadingAt": "2026-12-06T10:00:00Z"
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
