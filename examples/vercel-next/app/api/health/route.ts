import { NextResponse } from 'next/server';
import { getRuntimeConfigStatus, NO_STORE_CACHE_CONTROL } from '@/lib/terrascale';

export const dynamic = 'force-dynamic';

export function GET(): NextResponse {
  const status = getRuntimeConfigStatus();
  return NextResponse.json(
    {
      ok: true,
      configured: status.configured,
      database: status.database,
    },
    {
      status: 200,
      headers: {
        'Cache-Control': NO_STORE_CACHE_CONTROL,
      },
    },
  );
}
