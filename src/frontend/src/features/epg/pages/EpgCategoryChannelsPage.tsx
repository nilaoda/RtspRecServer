import { ChevronRight, Folder } from 'lucide-react'
import { Link } from 'react-router-dom'
import { useEpgContext } from '../context/useEpgContext'
import {
  Card,
  CardContent,
} from "@/components/ui/card"
import { Avatar, AvatarFallback, AvatarImage } from "@/components/ui/avatar"

export default function EpgCategoryChannelsPage() {
  const { channels } = useEpgContext()
  const categoryChannels = channels.slice(0, 4) // Mock data logic preserved

  return (
    <div className="space-y-4">
      <h2 className="flex items-center gap-2 text-xl font-semibold sm:text-2xl">
        <Folder className="h-5 w-5 sm:h-6 sm:w-6" />
        分类频道
      </h2>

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
    </div>
  )
}
