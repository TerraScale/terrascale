import { NextResponse, type NextRequest } from 'next/server';
import { parseCategoryParam, parseLimitParam, parseSearchParam } from '@/lib/schema';
import {
  getPublicCatalog,
  NO_STORE_CACHE_CONTROL,
  PUBLIC_CDN_CACHE_CONTROL,
} from '@/lib/terrascale';

export const dynamic = 'force-dynamic';

const ALLOWED_PARAMS = new Set(['category', 'q', 'limit']);

function errorResponse(status: number, code: string, message: string): NextResponse {
  return NextResponse.json(
    { error: { code, message } },
    {
      status,
      headers: {
        'Cache-Control': NO_STORE_CACHE_CONTROL,
      },
    },
  );
}

export async function GET(request: NextRequest): Promise<NextResponse> {
  const params = request.nextUrl.searchParams;
  for (const key of params.keys()) {
    if (!ALLOWED_PARAMS.has(key)) {
      return errorResponse(400, 'invalid_parameter', `Unsupported query parameter: ${key}`);
    }
  }

  const category = parseCategoryParam(params.get('category'));
  if (!category.ok) {
    return errorResponse(400, 'invalid_category', category.message);
  }
  const limit = parseLimitParam(params.get('limit'));
  if (!limit.ok) {
    return errorResponse(400, 'invalid_limit', limit.message);
  }
  const query = parseSearchParam(params.get('q'));
  if (!query.ok) {
    return errorResponse(400, 'invalid_query', query.message);
  }

  const result = await getPublicCatalog({
    category: category.value,
    query: query.value,
    limit: limit.value,
  });
  if (!result.ok) {
    return errorResponse(result.error.status, result.error.code, result.error.message);
  }

  return NextResponse.json(result.data, {
    status: 200,
    headers: {
      'Cache-Control': PUBLIC_CDN_CACHE_CONTROL,
      Vary: 'Accept-Encoding',
    },
  });
}
