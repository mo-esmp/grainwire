use std::collections::VecDeque;
use std::task::{Context, Poll, Waker};

/// What waits for one reader of the app: the client puts things in and goes on, however slow the reader is. The client's lock
/// guards it.
pub(crate) struct Queue<T> {
    items: VecDeque<T>,
    reader: Option<Waker>,
    is_over: bool,
}

impl<T> Default for Queue<T> {
    fn default() -> Self {
        Self { items: VecDeque::new(), reader: None, is_over: false }
    }
}

impl<T> Queue<T> {
    pub(crate) fn len(&self) -> usize {
        self.items.len()
    }

    /// Returns whom to wake once the lock is let go.
    #[must_use]
    pub(crate) fn push(&mut self, item: T) -> Option<Waker> {
        self.items.push_back(item);
        self.reader.take()
    }

    pub(crate) fn drop_oldest(&mut self) {
        self.items.pop_front();
    }

    /// Nothing more comes: the reader gets what waits, and then the end. Returns whom to wake.
    #[must_use]
    pub(crate) fn end(&mut self) -> Option<Waker> {
        self.is_over = true;
        self.reader.take()
    }

    pub(crate) fn poll(&mut self, context: &mut Context<'_>) -> Poll<Option<T>> {
        if let Some(item) = self.items.pop_front() {
            if self.items.is_empty() {
                self.items.shrink_to(32); // room for a burst is not kept
            }
            return Poll::Ready(Some(item));
        }
        if self.is_over {
            return Poll::Ready(None);
        }
        self.reader = Some(context.waker().clone());
        Poll::Pending
    }
}
