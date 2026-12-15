"""The database of the sample: three tables in SQLite, in memory."""

from __future__ import annotations

from sqlalchemy import StaticPool
from sqlalchemy.ext.asyncio import AsyncEngine, AsyncSession, async_sessionmaker, create_async_engine
from sqlalchemy.orm import DeclarativeBase, Mapped, mapped_column


class Base(DeclarativeBase):
    pass


class Product(Base):
    __tablename__ = "products"

    id: Mapped[int] = mapped_column(primary_key=True)
    name: Mapped[str]
    price: Mapped[int]


class User(Base):
    __tablename__ = "users"

    id: Mapped[int] = mapped_column(primary_key=True)
    email: Mapped[str]
    # Plain text on purpose: the sample needs a secret that an attack can leak.
    password: Mapped[str]
    display_name: Mapped[str]
    is_admin: Mapped[bool] = mapped_column(default=False)


class Order(Base):
    __tablename__ = "orders"

    id: Mapped[int] = mapped_column(primary_key=True)
    user_id: Mapped[int]
    total: Mapped[int]


def create_engine(url: str = "sqlite+aiosqlite://") -> AsyncEngine:
    # One connection for the whole app, so that the database in memory stays.
    return create_async_engine(url, poolclass=StaticPool)


async def create_shop(engine: AsyncEngine, products: int = 2) -> None:
    """Creates the tables and the first rows. It runs when the app starts, outside a request."""
    async with engine.begin() as connection:
        await connection.run_sync(Base.metadata.drop_all)
        await connection.run_sync(Base.metadata.create_all)

    async with async_sessionmaker(engine)() as session, session.begin():
        session.add_all(
            [
                Product(id=1, name="Laptop", price=1200),
                Product(id=2, name="Phone", price=800),
                *(Product(id=number, name=f"Cable {number}", price=5) for number in range(3, products + 1)),
                User(id=1, email="alice@example.com", password="correct-horse", display_name="Alice"),
                User(id=2, email="bob@example.com", password="battery-staple", display_name="Bob"),
                Order(id=1, user_id=1, total=50),
                Order(id=2, user_id=2, total=75),
            ]
        )


Session = AsyncSession
