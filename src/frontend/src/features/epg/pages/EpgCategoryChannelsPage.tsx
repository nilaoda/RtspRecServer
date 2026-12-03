import { useMemo } from 'react'
import { ArrowLeft, ChevronRight, Folder } from 'lucide-react'
import { Link, useParams } from 'react-router-dom'
import { useEpgContext } from '../context/useEpgContext'
import {
  Card,
  CardContent,
} from "@/components/ui/card"
import { Avatar, AvatarFallback, AvatarImage } from "@/components/ui/avatar"

export default function EpgCategoryChannelsPage() {
  const { category } = useParams<{ category: string }>()
  const { channels } = useEpgContext()

  const categoryChannels = useMemo(() => {
    if (!category) return []
    if (category === '未分类') {
      return channels.filter((channel) => channel.categories.length === 0)
    }
    return channels.filter((channel) => channel.categories.includes(category))
  }, [channels, category])

  return (
    <div className="space-y-4">
      <Link
        to="/epg/categories"
        className="inline-flex items-center gap-1.5 text-xs text-muted-foreground transition-colors hover:text-foreground"
      >
        <ArrowLeft className="h-3.5 w-3.5" />
        返回节目分类
      </Link>

      <h2 className="flex items-center gap-2 text-xl font-semibold sm:text-2xl">
        <Folder className="h-5 w-5 sm:h-6 sm:w-6" />
        {category || '分类频道'}
      </h2>

      {categoryChannels.length === 0 ? (
        <div className="flex min-h-[200px] items-center justify-center rounded-xl border border-dashed text-sm text-muted-foreground">
          该分类下暂无频道
        </div>
      ) : (
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 md:grid-cols-3 xl:grid-cols-4">
          {categoryChannels.map((channel) => {
            const metadata = [channel.language, channel.country].filter(Boolean).join(' · ')
            return (
              <Link
                key={channel.id}
                to={`/epg/channels/${encodeURIComponent(channel.id)}`}
                className="block rounded-xl focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
              >
                <Card className="h-full transition-shadow hover:shadow-md">
                  <CardContent className="flex items-center gap-3 p-3 sm:p-4">
                    <Avatar className="h-10 w-10 shrink-0">
                      <AvatarImage src={channel.iconUrl} alt={channel.name} />
                      <AvatarFallback className="bg-primary font-bold text-primary-foreground">
                        {channel.name.charAt(0)}
                      </AvatarFallback>
                    </Avatar>
                    <div className="min-w-0 flex-1">
                      <div className="truncate text-sm font-semibold" title={channel.name}>
                        {channel.name}
                      </div>
                      <div className="mt-0.5 truncate text-[11px] text-muted-foreground">
                        {channel.description || metadata || '暂无描述'}
                      </div>
                    </div>
                    <ChevronRight className="h-4 w-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                  </CardContent>
                </Card>
              </Link>
            )
          })}
        </div>
      )}
    </div>
  )
}
