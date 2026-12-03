import { ChevronRight, Folder } from 'lucide-react'
import { Link } from 'react-router-dom'
import { useEpgContext } from '../context/useEpgContext'

import {
  Card,
  CardContent,
} from "@/components/ui/card"

export default function EpgCategoriesPage() {
  const { categories } = useEpgContext()

  return (
    <div className="space-y-4">
      <h2 className="flex items-center gap-2 text-xl font-semibold sm:text-2xl">
        <Folder className="h-5 w-5 sm:h-6 sm:w-6" />
        节目分类
      </h2>

      {categories.length === 0 ? (
        <div className="flex min-h-[200px] items-center justify-center rounded-xl border border-dashed text-sm text-muted-foreground">
          暂无节目分类
        </div>
      ) : (
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 md:grid-cols-3 xl:grid-cols-4">
          {categories.map((category) => (
            <Link
              key={category}
              to={`/epg/categories/${encodeURIComponent(category)}`}
              className="block rounded-xl focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
            >
              <Card className="h-full transition-shadow hover:shadow-md">
                <CardContent className="flex items-center gap-3 p-3 sm:p-4">
                  <span className="grid h-10 w-10 shrink-0 place-items-center rounded-md bg-muted text-muted-foreground">
                    <Folder className="h-5 w-5" />
                  </span>
                  <div className="min-w-0 flex-1">
                    <div className="truncate text-sm font-semibold" title={category}>
                      {category}
                    </div>
                    <div className="mt-0.5 text-[11px] text-muted-foreground">
                      查看该分类下的所有频道
                    </div>
                  </div>
                  <ChevronRight className="h-4 w-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                </CardContent>
              </Card>
            </Link>
          ))}
        </div>
      )}
    </div>
  )
}
