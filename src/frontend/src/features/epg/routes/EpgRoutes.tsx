import { lazy } from 'react'
import type { RouteObject } from 'react-router-dom'

import { EpgProvider } from '../context/EpgContext'
import { EpgLayout } from '../layout/EpgLayout'

const EpgChannelsPage = lazy(() => import('../pages/EpgChannelsPage'))
const EpgChannelPage = lazy(() => import('../pages/EpgChannelPage'))
const EpgCurrentPage = lazy(() => import('../pages/EpgCurrentPage'))
const EpgCategoriesPage = lazy(() => import('../pages/EpgCategoriesPage'))
const EpgCategoryChannelsPage = lazy(() => import('../pages/EpgCategoryChannelsPage'))

export const epgRoutes: RouteObject[] = [
  {
    path: '/epg',
    element: (
      <EpgProvider>
        <EpgLayout />
      </EpgProvider>
    ),
    children: [
      // 横向频道网格作为节目表首页；current 为兼容旧链接保留的别名
      { index: true, element: <EpgCurrentPage /> },
      { path: 'channels', element: <EpgChannelsPage /> },
      { path: 'channels/:channelId', element: <EpgChannelPage /> },
      { path: 'current', element: <EpgCurrentPage /> },
      { path: 'categories', element: <EpgCategoriesPage /> },
      { path: 'categories/:category', element: <EpgCategoryChannelsPage /> }
    ]
  }
]