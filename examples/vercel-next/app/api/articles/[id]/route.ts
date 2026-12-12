import { NextResponse, type NextRequest } from 'next/server';
import { isValidArticleId } from '@/lib/schema';
import {
  getPublicArticle,
  NO_STORE_CACHE_CONTROL,
  PUBLIC_CDN_CACHE_CONTROL,
} from '@/lib/terrascale';

export const dynamic = 'force-dynamic';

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

export async function GET(
  request: NextRequest,
  context: { readonly params: Promise<{ readonly id: string }> },
): Promise<NextResponse> {
  if (request.nextUrl.searchParams.size > 0) {
    return errorResponse(400, 'invalid_parameter', 'This endpoint does not accept query parameters.');
  }
  const { id } = await context.params;
  if (!isValidArticleId(id)) {
    return errorResponse(400, 'invalid_id', 'Invalid article identifier.');
  }

  const result = await getPublicArticle(id);
  if (!result.ok) {
    return errorResponse(result.error.status, result.error.code, result.error.message);
  }

  return NextResponse.json(
    { item: result.data },
    {
      status: 200,
      headers: {
        'Cache-Control': PUBLIC_CDN_CACHE_CONTROL,
        Vary: 'Accept-Encoding',
      },
    },
  );
}
