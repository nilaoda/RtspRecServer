import { Suspense } from 'react'
import { RefreshCw, ArrowLeft } from 'lucide-react'
import { useEpgContext } from '../context/useEpgContext'
import Loading from '../../shared/Loading'
import PageHeader from '../../shared/PageHeader'
import { Link, Outlet, useLocation } from 'react-router-dom'
import { Button } from "@/components/ui/button"
import { cn } from '@/lib/utils'
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
  AlertDialogTrigger,
} from "@/components/ui/alert-dialog"

export const EpgLayout: React.FC = () => {
  const { refresh, loading, refreshing } = useEpgContext()
  const location = useLocation()

  const isDetailPage = location.pathname.includes('/epg/channels/')
  // 横向网格页（节目表首页）需要撑满纵向空间（列内独立滚动），与频道详情页同用全高布局
  const isFullHeightPage = isDetailPage || location.pathname === '/epg' || location.pathname === '/epg/current'
  const loadingIndicator = <Loading tip="正在加载节目表..." />

  return (
    <div className={cn(
      'flex flex-col gap-4',
      isFullHeightPage
        ? 'h-[calc(100dvh-5.5rem)] min-h-0 lg:h-[calc(100dvh-6.5rem)]'
        : 'min-h-[calc(100dvh-5.5rem)] lg:min-h-[calc(100dvh-6.5rem)]',
    )}>
      {isDetailPage ? (
        <div className="shrink-0">
          <Button variant="ghost" asChild className="-ml-2 gap-1.5 px-2 text-muted-foreground">
            <Link to="/epg">
              <ArrowLeft className="h-4 w-4" aria-hidden="true" />
              返回节目表
            </Link>
          </Button>
        </div>
      ) : (
        <PageHeader
          title="节目表"
          description="查看当前节目与各频道节目单，支持按频道和分类浏览。"
          actions={(
            <AlertDialog>
              <AlertDialogTrigger asChild>
                <Button variant="outline" disabled={loading || refreshing} className="gap-2">
                  <RefreshCw className="h-4 w-4" aria-hidden="true" />
                  {refreshing ? '正在刷新节目表...' : '刷新节目表'}
                </Button>
              </AlertDialogTrigger>
              <AlertDialogContent>
                <AlertDialogHeader>
                  <AlertDialogTitle>刷新节目表</AlertDialogTitle>
                  <AlertDialogDescription>
                    更新节目表需要从远程服务器下载并解析大量数据，请尽量不要频繁操作。确定要继续吗？
                  </AlertDialogDescription>
                </AlertDialogHeader>
                <AlertDialogFooter>
                  <AlertDialogCancel>取消</AlertDialogCancel>
                  <AlertDialogAction onClick={refresh}>确定</AlertDialogAction>
                </AlertDialogFooter>
              </AlertDialogContent>
            </AlertDialog>
          )}
        />
      )}

      <div className="flex-1 min-h-0" aria-busy={loading || refreshing}>
        {loading ? loadingIndicator : (
          <Suspense fallback={loadingIndicator}>
            <div className="h-full">
              <Outlet />
            </div>
          </Suspense>
        )}
      </div>
    </div>
  )
}
