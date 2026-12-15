"""The database work that the tests run on every driver. The same work with another size must have the same shapes."""

from __future__ import annotations

from typing import Any

from sqlalchemy import String, delete, insert, select, text, update
from sqlalchemy.orm import DeclarativeBase, Mapped, Session, mapped_column


class Base(DeclarativeBase):
    pass


class Note(Base):
    __tablename__ = "behaviorlock_notes"

    id: Mapped[int] = mapped_column(primary_key=True)
    title: Mapped[str] = mapped_column(String(50))
    stars: Mapped[int] = mapped_column(default=0)


def create(engine: Any) -> None:
    Base.metadata.drop_all(engine)
    Base.metadata.create_all(engine)
    with Session(engine) as session, session.begin():
        # One insert for each row: the ids are 1 to 8 in this order, and the sequence of the server knows it.
        for number in range(1, 9):
            session.add(Note(title=f"note {number}", stars=number % 3))
            session.flush()


def work(engine: Any, size: int) -> None:
    """The work of one request. `size` changes the number of rows and values, and must not change a shape."""
    with Session(engine) as session:
        session.add(Note(title="one"))
        session.flush()
        session.add_all([Note(title=f"many {number}") for number in range(size)])
        session.flush()
        session.execute(insert(Note), [{"title": f"list {number}"} for number in range(size)])
        session.execute(insert(Note).values([{"title": f"values {number}", "stars": 1} for number in range(size)]))

        session.scalars(select(Note).where(Note.id.in_(range(1, size + 1)))).all()
        session.scalars(select(Note).where(Note.title == "note 1").limit(size)).first()
        session.execute(select(Note.id, Note.title).where(Note.title.like(f"%{size}%"))).all()
        session.execute(
            text("SELECT id FROM behaviorlock_notes WHERE title = :title AND stars > :stars"),
            {"title": "a", "stars": size},
        ).all()
        session.execute(text("SELECT id FROM behaviorlock_notes WHERE title LIKE 'note%'")).fetchmany(2)

        session.execute(update(Note).where(Note.id == size).values(stars=Note.stars + 1))
        for note in session.scalars(select(Note).where(Note.id <= 2)).all():
            note.stars += size
        session.flush()
        session.execute(delete(Note).where(Note.title == f"many {size}"))
        session.rollback()


def inject(engine: Any, value: str) -> list[Any]:
    """A query with a deliberate weakness: the value goes into the text."""
    with Session(engine) as session:
        return list(session.execute(text(f"SELECT id, title FROM behaviorlock_notes WHERE title = '{value}'")).all())
